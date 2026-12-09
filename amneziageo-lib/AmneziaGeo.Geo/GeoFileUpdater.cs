using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Ход загрузки базы: процент (-1 при неизвестном размере), принятые байты и объявленный размер.
/// </summary>
public readonly record struct GeoDownload(int Percent, long Read, long Total);

/// <summary>
/// Загруженная и ещё не записанная база: источник, прежние сведения о его файле и содержимое (null, когда файл не менялся).
/// </summary>
public sealed record GeoFetch(GeoSource Source, GeoFileMetadata? Existing, byte[]? Data, string ETag, string LastModified, int Count);

/// <summary>
/// Downloads geo source files and records their update metadata.
/// </summary>
public sealed class GeoFileUpdater(IStateStore store, GeoHttp http, IGeoFileStore files)
{
    /// <summary>
    /// Downloads a source file and records its metadata.
    /// </summary>
    public async Task<GeoFileMetadata> UpdateAsync(GeoSource source, IProgress<GeoDownload>? progress = null, CancellationToken ct = default)
    {
        var fetched = await FetchAsync(source, progress, ct).ConfigureAwait(false);
        return await StoreAsync(fetched, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads a source file and checks what came; nothing is written.
    /// </summary>
    public async Task<GeoFetch> FetchAsync(GeoSource source, IProgress<GeoDownload>? progress = null, CancellationToken ct = default)
    {
        var existing = await store.GetGeoFileAsync(source.Name, ct).ConfigureAwait(false);
        var held = existing is not null && string.Equals(existing.SourceUrl, source.Url, StringComparison.OrdinalIgnoreCase) && OnDisk(source.Name)
            ? existing
            : null;
        var expected = source.ExpectedSha256;
        if (held is not null && expected.Length > 0 && !string.Equals(held.Sha256, expected, StringComparison.OrdinalIgnoreCase))
        {
            held = null;
        }

        var fresh = await DownloadAsync(source, held, progress, ct).ConfigureAwait(false);
        if (fresh is null)
        {
            return new GeoFetch(source, existing, null, string.Empty, string.Empty, 0);
        }

        var (data, etag, lastModified) = fresh.Value;
        if (expected.Length > 0 && !string.Equals(Convert.ToHexStringLower(SHA256.HashData(data)), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Geo database does not match the SHA-256 offered by the server.");
        }

        return new GeoFetch(source, existing, data, etag, lastModified, CountEntries(source, data));
    }

    /// <summary>
    /// Writes a downloaded file and records its metadata; a file that did not change keeps what was recorded.
    /// </summary>
    public async Task<GeoFileMetadata> StoreAsync(GeoFetch fetched, CancellationToken ct = default)
    {
        if (fetched.Data is null)
        {
            return fetched.Existing!;
        }

        await files.WriteAsync(fetched.Source.Name, fetched.Data, ct).ConfigureAwait(false);

        var sha = Convert.ToHexStringLower(SHA256.HashData(fetched.Data));
        var metadata = new GeoFileMetadata(fetched.Source.Name, fetched.Source.Url, DateTimeOffset.UtcNow, sha, fetched.Count, fetched.ETag, fetched.LastModified);
        await store.SaveGeoFileAsync(metadata, ct).ConfigureAwait(false);
        return metadata;
    }

    // Whether the file of a source stands on disk.
    private bool OnDisk(string name)
    {
        using var stream = files.OpenRead(name);

        return stream is not null;
    }

    private static int CountEntries(GeoSource source, byte[] data)
    {
        var isGeoip = source.Kind.Equals("geoip", StringComparison.OrdinalIgnoreCase);
        int count;
        try
        {
            count = isGeoip ? GeoIpDatabase.Countries(data).Count : GeoSiteDatabase.Categories(data).Count;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or FormatException)
        {
            throw new InvalidDataException(
                $"«{source.Url}» не похож на файл {source.Kind}.dat - не удалось разобрать. Укажите прямую ссылку на .dat (raw), а не на страницу репозитория.", ex);
        }

        if (count == 0)
        {
            throw new InvalidDataException(
                $"«{source.Url}» не содержит ни одной категории {source.Kind}. Похоже, это не .dat-файл - нужна прямая (raw) ссылка на geoip.dat / geosite.dat.");
        }

        return count;
    }

    // Dead host must fail fast, not hang on the OS SYN timeout.
    private static readonly TimeSpan _connectTimeout = TimeSpan.FromSeconds(12);

    // Body-stall bound: aborts when no byte arrives for this long.
    private static readonly TimeSpan _stallTimeout = TimeSpan.FromSeconds(30);

    private async Task<(byte[] Data, string ETag, string LastModified)?> DownloadAsync(GeoSource database, GeoFileMetadata? existing, IProgress<GeoDownload>? progress, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_connectTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Get, database.Url);
        if (existing is not null)
        {
            if (!string.IsNullOrEmpty(existing.ETag) && EntityTagHeaderValue.TryParse(existing.ETag, out var tag))
            {
                request.Headers.IfNoneMatch.Add(tag);
            }

            if (!string.IsNullOrEmpty(existing.LastModified)
                && DateTimeOffset.TryParse(existing.LastModified, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var since))
            {
                request.Headers.IfModifiedSince = since;
            }
        }

        using var response = await (database.Pin.Length == 0
            ? http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
            : http.SendPinnedAsync(request, database.Pin, HttpCompletionOption.ResponseHeadersRead, stall.Token)).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified && existing is not null)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var etag = response.Headers.ETag?.ToString() ?? string.Empty;
        if (existing is not null && !string.IsNullOrEmpty(existing.ETag) && string.Equals(existing.ETag, etag, StringComparison.Ordinal))
        {
            return null;
        }

        stall.CancelAfter(_stallTimeout);
        var total = response.Content.Headers.ContentLength;
        var lastModified = response.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;

        using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream(total is > 0 and < int.MaxValue ? (int)total : 0);
        var chunk = new byte[81920];
        long read = 0;
        var lastPercent = -1;
        int n;
        while ((n = await source.ReadAsync(chunk, stall.Token).ConfigureAwait(false)) > 0)
        {
            stall.CancelAfter(_stallTimeout);
            await buffer.WriteAsync(chunk.AsMemory(0, n), stall.Token).ConfigureAwait(false);
            read += n;
            if (total is > 0)
            {
                var percent = (int)(read * 100 / total.Value);
                if (percent != lastPercent)
                {
                    lastPercent = percent;
                    progress?.Report(new GeoDownload(percent, read, total.Value));
                }
            }
            else
            {
                progress?.Report(new GeoDownload(-1, read, 0));
            }
        }

        return (buffer.ToArray(), etag, lastModified);
    }
}
