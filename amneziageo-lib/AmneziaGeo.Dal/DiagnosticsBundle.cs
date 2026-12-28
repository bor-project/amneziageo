using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Dal;

/// <summary>
/// What the platform lends the archive: a note on a config, the effective configuration it runs on, the
/// destinations its live tunnel holds, the journal rows it keeps in memory and the library it keeps outside the
/// store. Each is optional and its absence is stated in the archive.
/// </summary>
public sealed record BundleSources(
    Func<string, CancellationToken, Task<string?>>? Note = null,
    Func<CancellationToken, Task<string>>? Runtime = null,
    Func<CancellationToken, Task<string>>? Cache = null,
    Func<CancellationToken, Task<IReadOnlyList<LogRow>>>? Recent = null,
    BundleLibrary? Library = null,
    Func<CancellationToken, Task<string>>? Gateway = null);

/// <summary>
/// The configurations and the list choice of a platform that keeps them outside the store.
/// </summary>
public sealed record BundleLibrary(IReadOnlyList<string> Names, Func<string, string?> Text, long? SelectedList);

/// <summary>
/// Builds a redacted diagnostics archive for support: the library summary, the effective configuration, the live
/// cache, the journal rows kept in memory, the diagnostic runs and the log tables.
/// </summary>
public sealed class DiagnosticsBundle(IStateStore store, SqliteLogStore logs)
{
    // Mask private/preshared key values; public keys and endpoints stay for diagnosis.
    private static readonly Regex KeyMaterial =
        new(@"(?i)((?:(?:private|preshared)[_ ]?key|amneziageo proxy list)\s*[=:]\s*)\S+");

    // Strip basic-auth credentials embedded in a URL.
    private static readonly Regex UrlCredentials =
        new(@"([a-zA-Z][a-zA-Z0-9+.\-]*://)[^/@\s:]+:[^/@\s]*@");

    // Strip the path/anti-probe token after the host in a ws/wss URL.
    private static readonly Regex WsUrlPathToken =
        new(@"(?i)(wss?://(?:[^/@\s]+@)?[^/@\s]+)/\S+");

    // Masks credential flags and labels.
    private static readonly Regex CredentialFlag =
        new(@"(?i)(--http-upgrade-credentials[=\s]+)\S+");
    private static readonly Regex CredentialLabel =
        new(@"(?i)(\b(?:credentials?|password|passwd|(?:access[_ -]?|refresh[_ -]?)?token|uuid|(?:vless|vmess)[_ -]?(?:id|user)|ag-hello|ticket|originlink)\s*[=:]\s*)\S+");
    private static readonly Regex DeviceCredential = new(
        """(\b(?:x-hwid|x-amneziageo-(?:installation|device-name)|(?:personal|xray)-installation)"?\s*[:=]\s*(?:\[\s*)?"?)[a-z0-9._~+/=\-]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Authorization =
        new(@"(?i)(\bauthorization\s*:\s*(?:bearer|basic)\s+|\bbearer\s+|authorization\.bearer\.)[a-z0-9._~+/=\-]+");
    private static readonly Regex JsonStringProperty =
        new("""(?<key>"(?:\\.|[^"\\])*")(?<separator>\s*:\s*)(?<value>"(?:\\.|[^"\\])*")""");
    private static readonly HashSet<string> JsonSecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "credential", "credentials", "password", "passwd", "privateKey", "private_key", "presharedKey", "preshared_key",
        "identityKey", "upstreamCredential", "token", "accessToken", "access_token", "refreshToken", "refresh_token", "authorization", "uuid",
        "x-amneziageo-installation", "x-amneziageo-device-name", PersonalSubscriptionState.InstallationKey, XrayOrigin.InstallationKey,
        "ag-hello", "x-hwid", "hwid", "ticket", "signature", "payload", "pass", "originLink", "export", "subscriptionUrl",
    };

    // The structured log tables and their file names inside the archive.
    private static readonly (string Table, string Entry)[] LogTables =
        [(SqliteLogStore.AgentTable, "ageo.log"), (SqliteLogStore.DnsTable, "dns.log"),
         (SqliteLogStore.RoutesTable, "routes.log"), (SqliteLogStore.ChecksTable, "checks.log"),
         (SqliteLogStore.ProbeTable, "probe.log")];

    // Rules of one routing list printed at most.
    private const int MaxRules = 200;

    /// <summary>
    /// Writes a diagnostics zip into a directory and returns its full path. The header opens the summary the
    /// platform builds for itself; the rest of the archive is what support has to read together - the effective
    /// configuration, the live cache, the journal rows kept in memory, the diagnostic runs and the logs.
    /// </summary>
    public async Task<string> WriteAsync(
        string directory,
        string header,
        Func<LogRow, string> render,
        BundleSources? sources = null,
        CancellationToken ct = default)
    {
        var parts = sources ?? new BundleSources();
        Directory.CreateDirectory(directory);
        PruneOld(directory);

        var stamp = DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var zipPath = Path.Combine(directory, $"ageo-diagnostics-{stamp}.zip");
        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        var summary = header + await LibraryAsync(parts.Note, parts.Library, ct).ConfigureAwait(false);

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(zip, "summary.txt", Redact(summary));
            AddText(zip, "config.txt", Redact(await SectionAsync(parts.Runtime, "the effective configuration", ct).ConfigureAwait(false)));
            AddText(zip, "cache.txt", Redact(await SectionAsync(parts.Cache, "the live routing cache", ct).ConfigureAwait(false)));
            AddText(zip, "recent.log", Redact(await RecentAsync(parts.Recent, render, ct).ConfigureAwait(false)));

            if (parts.Gateway is not null)
            {
                var report = await SectionAsync(parts.Gateway, "the gateway statistics", ct).ConfigureAwait(false);
                var sanitized = Redact(report);
                AddText(zip, "gateway.txt", sanitized);
            }

            foreach (var (table, entryName) in LogTables)
            {
                var temp = Path.Combine(directory, entryName);
                try
                {
                    await logs.ExportAsync(table, temp, row => Redact(render(row)), ct).ConfigureAwait(false);
                    zip.CreateEntryFromFile(temp, entryName, CompressionLevel.Optimal);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    var message = Redact(ex.Message);
                    AddText(zip, entryName, $"the '{table}' log could not be read: {message}");
                }
                finally
                {
                    try
                    {
                        File.Delete(temp);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
        }

        return zipPath;
    }

    // One archive entry the platform renders for itself; a failure becomes the entry's text, never a lost archive.
    private static async Task<string> SectionAsync(Func<CancellationToken, Task<string>>? source, string what, CancellationToken ct)
    {
        if (source is null)
        {
            return $"{what} is not available on this system";
        }

        try
        {
            return await source(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or UnauthorizedAccessException)
        {
            return $"{what} could not be read: {ex.Message}";
        }
    }

    // The journal rows the platform keeps in memory, one per line, oldest first.
    private static async Task<string> RecentAsync(Func<CancellationToken, Task<IReadOnlyList<LogRow>>>? source, Func<LogRow, string> render, CancellationToken ct)
    {
        if (source is null)
        {
            return "the journal rows kept in memory are not available on this system";
        }

        var text = new StringBuilder();
        foreach (var row in await source(ct).ConfigureAwait(false))
        {
            text.Append(render(row)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// Masks key material and credentials in a text.
    /// </summary>
    public static string Redact(string text)
    {
        text = JsonStringProperty.Replace(text, RedactJsonProperty);
        text = KeyMaterial.Replace(text, "$1[REDACTED]");
        text = DiagnosticLinks.Redact(text);
        text = UrlCredentials.Replace(text, "$1[REDACTED]@");
        text = WsUrlPathToken.Replace(text, "$1/[REDACTED]");
        text = CredentialFlag.Replace(text, "$1[REDACTED]");
        text = CredentialLabel.Replace(text, "$1[REDACTED]");
        text = DeviceCredential.Replace(text, "$1[REDACTED]");
        text = Authorization.Replace(text, "$1[REDACTED]");
        return text;
    }

    private static string RedactJsonProperty(Match match)
    {
        try
        {
            var key = JsonSerializer.Deserialize<string>(match.Groups["key"].Value) ?? "";
            var uuid = key.Equals("id", StringComparison.OrdinalIgnoreCase)
                && Guid.TryParse(JsonSerializer.Deserialize<string>(match.Groups["value"].Value), out _);
            return JsonSecretNames.Contains(key) || uuid
                ? match.Groups["key"].Value + match.Groups["separator"].Value + "\"[REDACTED]\""
                : match.Value;
        }
        catch (JsonException)
        {
            return match.Value;
        }
    }

    private async Task<TransportProxyState?> ProxyStateAsync(CancellationToken ct)
    {
        try
        {
            return await store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException)
        {
            return null;
        }
    }

    // The library: every config with its transport, geo, dns and exclusions, then the routing lists with their rules.
    private async Task<string> LibraryAsync(Func<string, CancellationToken, Task<string?>>? note, BundleLibrary? library, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var configs = library?.Names ?? await store.ListConfigNamesAsync(ct).ConfigureAwait(false);
        var proxies = await ProxyStateAsync(ct).ConfigureAwait(false);
        if (proxies is null)
        {
            sb.AppendLine("[transport proxies] catalog-unreadable");
        }

        sb.AppendLine($"[configs] ({configs.Count})");
        foreach (var config in configs)
        {
            sb.AppendLine($"  {config}:");
            var transport = await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
            var text = library is null ? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) : library.Text(config);
            var isXray = XrayClientProfile.IsConfig(text);
            if (isXray)
            {
                var settings = XrayTunSettings.Resolve(transport);
                sb.AppendLine("    transport:  Xray TUN");
                if (XrayClientProfile.Read(text) is { } profile)
                {
                    var (protocol, network, security) = profile.PrimaryOutbound;
                    sb.AppendLine($"    outbound:   {protocol} / {network} / {security}");
                }
                sb.AppendLine($"    mtu:        {settings.Mtu}");
                sb.AppendLine($"    ipv6:       {(settings.Ipv6 ? "on" : "off")}");
            }
            else
            {
                await AppendAmneziaTransportAsync(sb, config, text, transport, proxies, ct).ConfigureAwait(false);
                sb.AppendLine($"    ipv6:       {Ipv6Modes.Text(Ipv6Modes.Of(transport))} -> {(Ipv6Plan.Enabled(transport, text) ? "on" : "off")}");
                sb.AppendLine($"    router:     {(transport?.UseRouter != false ? "on" : "off")}");
            }

            sb.AppendLine($"    routing:    {(transport?.UseRouting != false ? "on" : "off")}");
            if (!isXray)
            {
                sb.AppendLine($"    inbound:    {(transport?.AllowInbound != true ? "off" : transport.InboundNetwork ? "tunnel network" : "server only")}");
                sb.AppendLine($"    signal:     {(transport?.AllowSignal != false ? "on" : "off")}");
            }
            sb.AppendLine($"    hold:       {(transport?.HoldTraffic != false ? "on" : "off")}");

            var geo = await store.GetTunnelGeoAsync(config, ct).ConfigureAwait(false);
            if (geo is not null)
            {
                sb.AppendLine($"    geo:        split={(geo.GeoSplit ? "on" : "off")}, {geo.Rules.Count} rule(s), {geo.Routes.Count} route(s), {geo.Domains.Count} domain(s)");
            }

            var dns = await store.GetConfigDnsAsync(config, ct).ConfigureAwait(false);
            sb.AppendLine($"    dns:        {(string.IsNullOrWhiteSpace(dns?.Servers) ? "auto (system)" : dns!.Servers)}");

            var exclusions = await store.GetConfigExclusionsAsync(config, ct).ConfigureAwait(false);
            var count = string.IsNullOrWhiteSpace(exclusions?.Exclusions)
                ? 0
                : exclusions!.Exclusions.Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
            sb.AppendLine($"    exclusions: {(exclusions is null ? "default (RFC1918 + local subnets)" : $"{count} entr(ies)")}");

            var line = note is null ? null : await note(config, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(line))
            {
                sb.AppendLine($"    last error: {line}");
            }
        }

        var lists = await store.ListRoutingListsAsync(ct).ConfigureAwait(false);
        if (lists.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[routing lists] ({lists.Count})");
            foreach (var list in lists)
            {
                sb.AppendLine($"  [{list.Id}] {list.Name}: {list.Rules.Count} rule(s), {list.Routes.Count} route(s), {list.Domains.Count} domain(s)");
                foreach (var rule in list.Rules.Take(MaxRules))
                {
                    sb.AppendLine($"    {RuleText(rule)}");
                }

                if (list.Rules.Count > MaxRules)
                {
                    sb.AppendLine($"    ... {list.Rules.Count - MaxRules} more rule(s)");
                }
            }
        }

        var selected = library is null ? await store.GetSelectedRoutingListAsync(ct).ConfigureAwait(false) : library.SelectedList;
        sb.AppendLine();
        sb.AppendLine($"[routing] {(selected is null ? "off (no list)" : $"list {selected}")}");

        var sources = await store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        if (sources.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"[geo sources] ({sources.Count})");
            foreach (var source in sources)
            {
                var meta = await store.GetGeoFileAsync(source.Name, ct).ConfigureAwait(false);
                sb.AppendLine($"  {source.Name} ({source.Kind}): {meta?.CategoryCount ?? 0} categor(ies), updated {meta?.UpdatedAt.ToString("u", CultureInfo.InvariantCulture) ?? "never"}");
            }
        }

        return sb.ToString();
    }

    private async Task AppendAmneziaTransportAsync(
        StringBuilder sb,
        string config,
        string? text,
        ConfigTransport? transport,
        TransportProxyState? proxies,
        CancellationToken ct)
    {
        var offer = await ServerOfferStore.ReadAsync(store, config, text, ct).ConfigureAwait(false);
        var mtu = transport is { Mtu: > 0 } ? transport.Mtu.ToString(CultureInfo.InvariantCulture) : "default";
        sb.AppendLine($"    mtu:        {mtu}");
        sb.AppendLine($"    server:     {(offer.Ours ? $"ours {offer.Version}, offers {string.Join(", ", offer.Features.Keys)}" : "not ours or not asked")}");
        var selection = proxies?.Selections.FirstOrDefault(one => one.Config == config);
        if (proxies is null)
        {
            sb.AppendLine("    transport:  catalog-unreadable");
        }
        else if (selection is not null)
        {
            sb.AppendLine(selection.Reference is { } reference
                ? $"    transport:  proxy {reference.Source}/{reference.Id}"
                : "    transport:  none (plain UDP)");
        }
        else if (transport?.UseWebSocket == true)
        {
            sb.AppendLine(WsEndpoint.Of(text, offer, transport) is { } front
                ? $"    websocket:  on -> {front.Display()} ({WsEndpoint.SourceOf(text, offer).ToString().ToLowerInvariant()})"
                : "    websocket:  on, the server offers no front");
        }
        else
        {
            sb.AppendLine("    websocket:  off (plain UDP)");
        }
    }

    // A rule in the form the lists are written in: its role, its kind and its value.
    private static string RuleText(GeoRule rule)
    {
        var kind = rule.Kind switch
        {
            GeoRuleKind.GeoSite => "geosite",
            GeoRuleKind.GeoIp => "geoip",
            GeoRuleKind.Domain => "domain",
            GeoRuleKind.App => "app",
            _ => "cidr",
        };
        return $"{rule.Role.ToString().ToLowerInvariant()}|{kind}:{rule.Value}";
    }

    private static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    // Drop bundles older than a week.
    private static void PruneOld(string directory)
    {
        try
        {
            var cutoff = DateTimeOffset.Now.AddDays(-7);
            foreach (var old in Directory.EnumerateFiles(directory, "ageo-diagnostics-*.zip"))
            {
                if (File.GetLastWriteTime(old) < cutoff)
                {
                    File.Delete(old);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruning is never worth failing a collection over.
        }
    }
}
