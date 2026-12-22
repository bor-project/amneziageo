using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Geo;

/// <summary>
/// Источник по умолчанию: чем он является, откуда обновляется, какая копия лежит в комплекте, под каким именем
/// хранится (пустое - вид и место) и с какого набора он в нём.
/// </summary>
public readonly record struct GeoDefaultSource(string Kind, string Url, string Bundled, string Name = "", int Since = 1);

/// <summary>
/// The default geo sources seeded for a fresh install (standard v2ray-format geosite/geoip the app
/// already parses, e.g. geosite:youtube). Shared by the startup seeder and the installer-triggered
/// download op so both agree on what a fresh install ships.
/// </summary>
public static class GeoDefaults
{
    /// <summary>
    /// Состав набора по умолчанию: растёт, когда добавляются источники.
    /// </summary>
    public const int SeedVersion = 6;

    private const string SeedVersionKey = "geo.seed-version";
    private const string ProjectUrl = "https://raw.githubusercontent.com/bor-project/amneziageo-geo/release/";

    /// <summary>
    /// Источники по умолчанию в том порядке, в каком они перекрывают друг друга.
    /// </summary>
    public static readonly GeoDefaultSource[] Sources =
    [
        new(
            "geoip",
            "https://github.com/jameszeroX/zkeen-ip/releases/latest/download/zkeenip.dat",
            "",
            "zkeenip",
            3),
        new(
            "geosite",
            "https://github.com/Loyalsoldier/v2ray-rules-dat/releases/latest/download/geosite.dat",
            ""),
        new(
            "geoip",
            "https://github.com/Loyalsoldier/v2ray-rules-dat/releases/latest/download/geoip.dat",
            ""),
        new(
            "geosite",
            "https://github.com/runetfreedom/russia-blocked-geosite/releases/latest/download/geosite-ru-only.dat",
            "geosite-ru-only.dat",
            Since: 2),
        new(
            "geoip",
            "https://github.com/runetfreedom/russia-blocked-geoip/releases/latest/download/geoip-ru-only.dat",
            "geoip-ru-only.dat",
            Since: 2),
    ];

    /// <summary>
    /// Adds the default sources the install has not been given: every one to a fresh install, the ones that joined
    /// the set since to an install seeded before; unpacks the copies shipped with the app.
    /// </summary>
    public static async Task<bool> SeedAsync(IStateStore store, IGeoFileStore? files, ILogger? logger, CancellationToken ct)
    {
        var stamp = await store.GetSettingAsync(SeedVersionKey, ct).ConfigureAwait(false);
        var existing = await store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        var given = int.TryParse(stamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seeded)
            ? seeded
            : existing.Count == 0 ? 0 : 1;
        if (given >= SeedVersion)
        {
            return false;
        }

        var held = existing.OrderBy(row => row.Position).ToList();
        await MarkExistingAsync(store, held, ct).ConfigureAwait(false);
        var added = false;

        foreach (var source in Sources.Where(source => source.Since > given))
        {
            if (held.Exists(row => Same(row, source)))
            {
                continue;
            }

            var position = Place(held, source);
            foreach (var later in held.Where(row => row.Position >= position).ToList())
            {
                var moved = later with { Position = later.Position + 1 };
                await store.SaveGeoSourceAsync(moved, ct).ConfigureAwait(false);
                held[held.IndexOf(later)] = moved;
            }

            var name = Name(held, source.Name, source.Kind, position);
            var row = new GeoSource(name, source.Kind, source.Url, position, Key(source));
            await store.SaveGeoSourceAsync(row, ct).ConfigureAwait(false);
            held.Add(row);
            held.Sort((one, other) => one.Position.CompareTo(other.Position));
            added = true;
            logger?.LogInformation("added the standard rule database {Name} from {Url}; country and service rules are matched against it", name, source.Url);
            await UnpackAsync(store, files, name, source, logger, ct).ConfigureAwait(false);
        }

        await store.SetSettingAsync(SeedVersionKey, SeedVersion.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        return added;
    }

    // Отвечает, тот ли это источник по умолчанию: по имени или по адресу.
    private static bool Same(GeoSource row, GeoDefaultSource source) =>
        row.DefaultKey == Key(source) || SameUrl(row.Url, source.Url);

    private static string Key(GeoDefaultSource source) =>
        source.Name.Length > 0 ? source.Name : Path.GetFileNameWithoutExtension(new Uri(source.Url).AbsolutePath);

    private static string Name(List<GeoSource> held, string name, string kind, int position) =>
        name.Length > 0 && !held.Exists(source => source.Name == name) ? name : GeoSourceNames.Free(held, kind, position);

    private static bool SameUrl(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    internal static bool IsProject(OfferedSource source) =>
        SameUrl(source.Url, $"{ProjectUrl}{source.Kind}.dat") && source.Kind is "geoip" or "geosite";

    private static string ProjectKey(string kind) => kind == "geoip" ? "amneziageo" : "amneziageo-geosite";

    private static async Task MarkExistingAsync(IStateStore store, List<GeoSource> held, CancellationToken ct)
    {
        for (var index = 0; index < held.Count; index++)
        {
            var row = held[index];
            if (row.DefaultKey.Length != 0)
            {
                continue;
            }

            var key = Sources.Where(one => one.Kind == row.Kind && SameUrl(one.Url, row.Url))
                .Select(Key).FirstOrDefault();
            key ??= row.Name == ProjectKey(row.Kind) && IsProject(new OfferedSource(row.Name, row.Kind, row.Url))
                ? row.Name
                : null;
            if (key is null || held.Exists(one => one.DefaultKey == key))
            {
                continue;
            }

            var marked = row with { DefaultKey = key };
            await store.SaveGeoSourceAsync(marked, ct).ConfigureAwait(false);
            held[index] = marked;
        }
    }

    private static async Task<List<GeoSource>> ProjectCatalogAsync(IStateStore store, CancellationToken ct)
    {
        var stored = await store.GetSettingAsync(StateKeys.ProjectGeoCatalog, ct).ConfigureAwait(false);
        return string.IsNullOrEmpty(stored) ? [] : JsonSerializer.Deserialize<List<GeoSource>>(stored) ?? [];
    }

    internal static async Task<TakenSources> TakeProjectAsync(
        IStateStore store, List<GeoSource> held, IReadOnlyList<OfferedSource> offered, CancellationToken ct)
    {
        var catalog = await ProjectCatalogAsync(store, ct).ConfigureAwait(false);
        var added = new List<GeoSource>();
        var moved = new List<GeoSource>();
        foreach (var source in offered.Where(IsProject).DistinctBy(one => one.Kind))
        {
            var key = ProjectKey(source.Kind);
            var prior = catalog.Find(one => one.DefaultKey == key);
            var draft = new GeoSource(key, source.Kind, source.Mirror.Length == 0 ? source.Url : source.Mirror, 0, key, source.Pin, source.Digest);
            if (prior is null || prior != draft)
            {
                catalog.RemoveAll(one => one.DefaultKey == key);
                catalog.Add(draft);
            }

            var row = held.Find(one => one.DefaultKey == key);
            if (row is null)
            {
                if (prior is not null || held.Exists(one => SameUrl(one.Url, draft.Url)))
                {
                    continue;
                }

                var inserted = Append(held, draft);
                await store.SaveGeoSourceAsync(inserted, ct).ConfigureAwait(false);
                added.Add(inserted);
            }
            else if (SameUrl(row.Url, source.Url) || prior is not null && SameUrl(row.Url, prior.Url) && row.Kind == prior.Kind && row.Pin == prior.Pin)
            {
                var replacement = row with { Url = draft.Url, Kind = draft.Kind, Pin = draft.Pin, ExpectedSha256 = draft.ExpectedSha256 };
                if (replacement != row)
                {
                    await store.SaveGeoSourceAsync(replacement, ct).ConfigureAwait(false);
                    held[held.IndexOf(row)] = replacement;
                    moved.Add(replacement);
                }
                else if (await store.GetGeoFileAsync(row.Name, ct).ConfigureAwait(false) is null)
                {
                    moved.Add(row);
                }
            }
        }

        if (catalog.Count > 0)
        {
            var data = JsonSerializer.Serialize(catalog);
            if (await store.GetSettingAsync(StateKeys.ProjectGeoCatalog, ct).ConfigureAwait(false) != data)
            {
                await store.SetSettingAsync(StateKeys.ProjectGeoCatalog, data, ct).ConfigureAwait(false);
            }
        }

        return new TakenSources(added, moved);
    }

    /// <summary>
    /// Restores the standard sources.
    /// </summary>
    public static async Task<IReadOnlyList<GeoSource>> RestoreAsync(IStateStore store, CancellationToken ct)
    {
        var held = (await store.ListGeoSourcesAsync(ct).ConfigureAwait(false)).ToList();
        var catalog = await ProjectCatalogAsync(store, ct).ConfigureAwait(false);
        var drafts = Sources.Select(source => new GeoSource(source.Name, source.Kind, source.Url, 0, Key(source)))
            .Concat(catalog);
        var restored = new List<GeoSource>();
        foreach (var draft in drafts)
        {
            var row = held.Find(one => one.DefaultKey == draft.DefaultKey);
            if (row is null && held.Exists(one => SameUrl(one.Url, draft.Url)))
            {
                continue;
            }

            var replacement = row is null
                ? Append(held, draft)
                : row with { Kind = draft.Kind, Url = draft.Url, Pin = draft.Pin, ExpectedSha256 = draft.ExpectedSha256 };
            if (replacement != row)
            {
                await store.SaveGeoSourceAsync(replacement, ct).ConfigureAwait(false);
            }

            restored.Add(replacement);
        }

        return restored;
    }

    private static GeoSource Append(List<GeoSource> held, GeoSource draft)
    {
        var position = held.Count == 0 ? 1 : held.Max(one => one.Position) + 1;
        var source = draft with { Name = Name(held, draft.Name, draft.Kind, position), Position = position };
        held.Add(source);
        return source;
    }

    // Возвращает место источника: перед первым стандартным, который идёт за ним в наборе, иначе последним.
    private static int Place(List<GeoSource> held, GeoDefaultSource source)
    {
        foreach (var next in Sources.SkipWhile(one => one != source).Skip(1))
        {
            var found = held.Find(row => Same(row, next));
            if (found is not null)
            {
                return found.Position;
            }
        }

        return held.Count == 0 ? 1 : held.Max(row => row.Position) + 1;
    }

    // Кладёт копию из комплекта, чтобы правила работали до первой загрузки.
    private static async Task UnpackAsync(IStateStore store, IGeoFileStore? files, string name, GeoDefaultSource source, ILogger? logger, CancellationToken ct)
    {
        if (files is null || source.Bundled.Length == 0 || await store.GetGeoFileAsync(name, ct).ConfigureAwait(false) is not null)
        {
            return;
        }

        try
        {
            var data = Bundled(source.Bundled);
            if (data is null)
            {
                return;
            }

            var count = source.Kind.Equals("geoip", StringComparison.OrdinalIgnoreCase)
                ? GeoIpDatabase.Countries(data).Count
                : GeoSiteDatabase.Categories(data).Count;

            await files.WriteAsync(name, data, ct).ConfigureAwait(false);
            var sha = Convert.ToHexStringLower(SHA256.HashData(data));
            await store.SaveGeoFileAsync(new GeoFileMetadata(name, source.Url, DateTimeOffset.UtcNow, sha, count), ct).ConfigureAwait(false);
            logger?.LogInformation("unpacked the bundled copy of {Name} with {Count} categories; the rules work before the first download", name, count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "the bundled copy of {Name} could not be unpacked; the database is downloaded on the first update instead", name);
        }
    }

    private static byte[]? Bundled(string file)
    {
        using var stream = typeof(GeoDefaults).Assembly.GetManifestResourceStream($"AmneziaGeo.Geo.Bundled.{file}");
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
