using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

/// <summary>
/// Связывает текущий вариант профиля с исходным подписанным экспортом.
/// </summary>
public static class XrayOrigin
{
    public const string Prefix = "xray-origin:";
    public const string InstallationKey = "xray-installation";
    private static readonly SemaphoreSlim Writes = new(1, 1);

    private sealed record Origin(string Export, string Current);

    public static async Task<string> HwidAsync(IStateStore store, CancellationToken ct)
    {
        await Writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var id = await store.GetSettingAsync(InstallationKey, ct).ConfigureAwait(false);
            if (id is null)
            {
                var bytes = RandomNumberGenerator.GetBytes(24);
                var value = Convert.ToHexStringLower(bytes);
                await store.SetSettingAsync(InstallationKey, value, ct).ConfigureAwait(false);
                id = await store.GetSettingAsync(InstallationKey, ct).ConfigureAwait(false);
            }

            return id is { Length: 48 } && id.All(char.IsAsciiHexDigit)
                ? id : throw new InvalidDataException("Invalid installation identity.");
        }
        finally
        {
            Writes.Release();
        }
    }

    public static async Task<bool> ImportAsync(
        IStateStore store,
        string config,
        string link,
        CancellationToken ct,
        string? currentText = null)
    {
        var ticket = XrayHelloVerifier.ReadTicket(link);
        if (ticket is null)
        {
            return false;
        }

        var generation = ServerOfferStore.CacheGeneration(store, config);
        using var lease = await ServerOfferStore.EnterCacheWriteAsync(store, config, generation, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }

        var text = currentText ?? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        if (!XrayClientProfile.IsConfig(text) || text is null)
        {
            return false;
        }

        var existing = await ReadAsync(store, config, ct, text).ConfigureAwait(false);
        if (existing is not null && (existing.Issuer != ticket.Issuer || existing.SigningKey != ticket.SigningKey
            || existing.Subscription != ticket.Subscription || existing.Profile != ticket.Profile || existing.Node != ticket.Node))
        {
            return false;
        }

        var target = new SignedXrayTarget(ticket);
        if (await RevokedAsync(store, target, ct).ConfigureAwait(false))
        {
            return false;
        }

        var old = await ExportAsync(store, config, ct, text).ConfigureAwait(false);
        if (old != link)
        {
            await ServerOfferStore.InvalidateUnderLeaseAsync(store, config, ct).ConfigureAwait(false);
            await SaveAsync(store, config, link, text, ct).ConfigureAwait(false);
        }

        return true;
    }

    public static async Task<string?> ExportAsync(
        IStateStore store,
        string config,
        CancellationToken ct,
        string? currentText = null)
    {
        var text = currentText ?? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        return await OriginalAsync(store, config, text, ct).ConfigureAwait(false);
    }

    public static async Task<XraySignedTicket?> ReadAsync(
        IStateStore store,
        string config,
        CancellationToken ct,
        string? currentText = null)
    {
        var link = await ExportAsync(store, config, ct, currentText).ConfigureAwait(false);
        return XrayHelloVerifier.ReadTicket(link);
    }

    public static async Task<IHelloTarget?> TargetAsync(
        IStateStore store,
        string config,
        string? text,
        CancellationToken ct)
    {
        var target = ConfigServices.HelloTarget(text);
        if (target is null && XrayClientProfile.IsConfig(text))
        {
            var original = await OriginalAsync(store, config, text, ct).ConfigureAwait(false);
            target = ConfigServices.HelloTarget(original);
        }

        if (target is SignedXrayTarget signed && await RevokedAsync(store, signed, ct).ConfigureAwait(false))
        {
            return null;
        }

        return target;
    }

    public static async Task UpdateLinkAsync(
        IStateStore store,
        string config,
        string before,
        string after,
        CancellationToken ct)
    {
        var original = await OriginalAsync(store, config, before, ct).ConfigureAwait(false);
        if (original is not null && XrayClientProfile.IsConfig(after))
        {
            await SaveAsync(store, config, original, after, ct).ConfigureAwait(false);
        }
    }

    private static async Task<string?> OriginalAsync(
        IStateStore store,
        string config,
        string? text,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var key = Prefix + config;
        var raw = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(raw))
        {
            var value = JsonSerializer.Deserialize<Origin>(raw);
            if (value is not null && value.Current == Digest(text))
            {
                return value.Export;
            }
        }

        return XrayHelloVerifier.ReadTicket(text) is null ? null : text;
    }

    private static Task SaveAsync(
        IStateStore store,
        string config,
        string link,
        string text,
        CancellationToken ct)
    {
        var key = Prefix + config;
        var digest = Digest(text);
        var origin = new Origin(link, digest);
        var raw = JsonSerializer.Serialize(origin);
        return store.SetSettingAsync(key, raw, ct);
    }

    internal static async Task MoveAsync(
        IStateStore store,
        string config,
        string? newName,
        CancellationToken ct)
    {
        var key = Prefix + config;
        var raw = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(raw))
        {
            if (newName is not null)
            {
                var next = Prefix + newName;
                await store.SetSettingAsync(next, raw, ct).ConfigureAwait(false);
            }

            await store.SetSettingAsync(key, string.Empty, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> RevokedAsync(IStateStore store, SignedXrayTarget target, CancellationToken ct)
    {
        var key = "xray-revoked:" + target.Mark();
        var value = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        return value == "1";
    }

    public static async Task RevokeAsync(
        IStateStore store,
        string config,
        SignedXrayTarget target,
        CancellationToken ct)
    {
        var key = "xray-revoked:" + target.Mark();
        await store.SetSettingAsync(key, "1", ct).ConfigureAwait(false);
        await MoveAsync(store, config, null, ct).ConfigureAwait(false);
    }

    public static async Task<bool> AcceptRevisionAsync(
        IStateStore store,
        string scope,
        long revision,
        CancellationToken ct,
        string digest = "",
        bool dryRun = false)
    {
        var key = "xray-revision:" + Digest(scope);
        await Writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var raw = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            var stamp = revision.ToString(CultureInfo.InvariantCulture) + ":" + digest;
            if (raw is not null)
            {
                var previous = raw.Split(':', 2);
                if (!long.TryParse(previous[0], CultureInfo.InvariantCulture, out var latest) || latest >= revision)
                {
                    return stamp == raw;
                }
            }

            if (!dryRun)
            {
                await store.SetSettingAsync(key, stamp, ct).ConfigureAwait(false);
            }
            return true;
        }
        finally
        {
            Writes.Release();
        }
    }

    internal static string Digest(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }
}

public sealed class SignedXrayTarget : IHelloTarget
{
    /// <summary>
    /// ctor
    /// </summary>
    internal SignedXrayTarget(XraySignedTicket ticket)
    {
        Ticket = ticket;
        var identity = $"{ticket.Issuer:N}:{ticket.Node:N}:{ticket.Profile:N}:{ticket.Subscription}:{ticket.Credential}:{ticket.Fingerprint}:{ticket.Address}:{ticket.SigningKey}";
        _mark = XrayOrigin.Digest(identity);
    }

    private readonly string _mark;
    public XraySignedTicket Ticket { get; }
    public string Mark() => _mark;
    public override string ToString() => "Xray";
}
