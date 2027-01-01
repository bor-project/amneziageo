using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

/// <summary>
/// One place a speed run measures at the server of a config: where bytes are pulled from and where they are sent to.
/// </summary>
/// <param name="Down">The address a run pulls bytes from.</param>
/// <param name="Up">The address a run sends bytes to.</param>
public sealed record SpeedLeg(string Down, string Up);

/// <summary>
/// The subscription a server of ours names for a config.
/// </summary>
/// <param name="Url">The address the subscription is read at.</param>
/// <param name="Revision">The mark of what the subscription hands out now.</param>
/// <param name="Pin">The SHA-256 of the certificate the address answers under, empty when it names none.</param>
/// <param name="Fault">Why the server keeps the subscription off: a certificate not every client takes; empty while it
/// does not.</param>
/// <param name="Detail">The date, the name or the authority the fault is about.</param>
public sealed record OfferedSubscription(string Url, string Revision, string Pin, string Fault = "", string Detail = "", string ConfigurationRevision = "");

/// <summary>
/// Where a server of ours hands out the releases of the client.
/// </summary>
/// <param name="Url">The address the manifests of the channels and the files lie under, ending in a slash.</param>
/// <param name="Default">Whether the server asks to be taken for the updates while the device has picked none.</param>
/// <param name="Pin">The SHA-256 of the certificate the address answers under, empty when it names none.</param>
public sealed record OfferedUpdates(string Url, bool Default, string Pin);

/// <summary>
/// What a server of ours picked for the name servers of a config and where its resolver answers the config.
/// </summary>
/// <param name="Mode">What the client, its template or the server picked: routing, panel, network, own or endpoint.</param>
/// <param name="Servers">The name servers of the DNS line of the file, none when it leaves them to the network.</param>
/// <param name="Resolver">The addresses the resolver of the server answers the config on inside the tunnel, none while it does not.</param>
public sealed record OfferedDns(string Mode, IReadOnlyList<string> Servers, IReadOnlyList<string> Resolver)
{
    /// <summary>
    /// The mode that leaves the name servers to the network of the device.
    /// </summary>
    public const string NetworkMode = "network";
}

/// <summary>
/// A geo source a server of ours hands its clients.
/// </summary>
/// <param name="Name">The name the server knows the source by, empty when it names none.</param>
/// <param name="Kind">geoip or geosite.</param>
/// <param name="Url">The address the file of the source is fetched from.</param>
public sealed record OfferedSource(string Name, string Kind, string Url, string Mirror = "", string Pin = "", string Digest = "");

/// <summary>
/// A routing list a server of ours hands its clients.
/// </summary>
/// <param name="Name">The name the list takes.</param>
/// <param name="Rules">The rules of the list, each led by what it does with the traffic.</param>
/// <param name="AllUdp">Whether every UDP packet goes through the tunnel.</param>
/// <param name="Full">Whether everything goes through the tunnel but what goes directly.</param>
/// <param name="Id">The identifier the server knows the list by, empty when it names none.</param>
/// <param name="Updated">When the server last changed the list, null when it does not say.</param>
/// <param name="Default">Whether the list is put in use when it is added and none is in use.</param>
/// <param name="Source">The name of the configuration the list came with, empty when the server names none.</param>
/// <param name="ReadOnly">Whether the list is kept as the server hands it out and takes its versions as they come.</param>
public sealed record OfferedPreset(
    string Name,
    IReadOnlyList<string> Rules,
    bool AllUdp,
    bool Full,
    string Id = "",
    DateTimeOffset? Updated = null,
    bool Default = false,
    string Source = "",
    bool ReadOnly = false)
{
    /// <summary>
    /// Renders the list the way a server hands it out.
    /// </summary>
    public string ToPayload()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", Name);
            writer.WriteStartArray("rules");
            foreach (var rule in Rules)
            {
                writer.WriteStringValue(rule);
            }

            writer.WriteEndArray();
            writer.WriteBoolean("allUdp", AllUdp);
            writer.WriteBoolean("full", Full);
            writer.WriteString("id", Id);
            if (Updated is { } when)
            {
                writer.WriteString("updated", when);
            }

            writer.WriteBoolean("default", Default);
            writer.WriteString("source", Source);
            writer.WriteBoolean("readOnly", ReadOnly);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads a list back from what <see cref="ToPayload"/> rendered; null when the text holds none.
    /// </summary>
    public static OfferedPreset? Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        try
        {
            using var json = JsonDocument.Parse(payload);

            return ServerOffer.Preset(json.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// What a server of ours offers one config: its version, the name it holds the client under and the arguments of
/// every feature by name.
/// </summary>
public sealed partial class ServerOffer
{
    /// <summary>
    /// The word a server of ours answers under.
    /// </summary>
    public const string ServerName = "amneziageo";

    /// <summary>
    /// The feature that carries the tunnel inside a websocket.
    /// </summary>
    public const string WebSocketFeature = "websocket";

    /// <summary>
    /// The feature that publishes transport proxies.
    /// </summary>
    public const string ProxiesFeature = "proxies";

    public const string ProxiesV2Feature = "proxiesV2";

    public const string InboundAccessFeature = "inboundAccess";
    public const string RoutingFeature = "routing";

    /// <summary>
    /// The feature that measures the speed of the way to the server.
    /// </summary>
    public const string SpeedFeature = "speed";

    /// <summary>
    /// The feature that names the subscription of the client.
    /// </summary>
    public const string SubscriptionFeature = "subscription";

    /// <summary>
    /// The feature that names the geo sources the client holds.
    /// </summary>
    public const string SourcesFeature = "sources";

    /// <summary>
    /// The feature that names the routing lists the client holds.
    /// </summary>
    public const string PresetsFeature = "presets";

    /// <summary>
    /// The feature that names where the device takes the signal to disconnect.
    /// </summary>
    public const string DisconnectFeature = "disconnect";

    /// <summary>
    /// The feature that names the name servers of the config and the resolver of the server.
    /// </summary>
    public const string DnsFeature = "dns";

    /// <summary>
    /// The feature that names where the server hands out the releases of the client.
    /// </summary>
    public const string UpdatesFeature = "updates";

    /// <summary>
    /// The feature that names where the hello answers plain inside the tunnel.
    /// </summary>
    public const string InsideFeature = "inside";

    /// <summary>
    /// The feature that names where the services of the server answer at its host and inside the tunnel.
    /// </summary>
    public const string ServicesFeature = "services";

    /// <summary>
    /// The most name servers one answer is taken with.
    /// </summary>
    public const int MaxDnsServers = 8;

    /// <summary>
    /// The most addresses the signal to disconnect is taken from.
    /// </summary>
    public const int MaxSignalSources = 8;

    /// <summary>
    /// The most geo sources one answer is taken for.
    /// </summary>
    public const int MaxSources = 64;

    /// <summary>
    /// Maximum update sources accepted from one server.
    /// </summary>
    public const int MaxUpdateSources = 64;

    /// <summary>
    /// The most routing lists one answer is taken for.
    /// </summary>
    public const int MaxPresets = 32;

    /// <summary>
    /// The most rules one offered routing list is taken with.
    /// </summary>
    public const int MaxPresetRules = 1024;

    /// <summary>
    /// The longest name an offered routing list is taken under.
    /// </summary>
    public const int MaxPresetName = 64;

    /// <summary>
    /// The longest identifier an offered routing list is taken under.
    /// </summary>
    public const int MaxPresetId = 64;

    /// <summary>
    /// The longest name of a configuration an offered routing list is taken with.
    /// </summary>
    public const int MaxPresetSource = 128;

    private static readonly string[] PresetRoles = ["proxy", "direct", "block"];
    private static readonly string[] PresetKinds = ["geosite", "geoip", "domain", "cidr", "app"];

    private readonly Dictionary<string, JsonElement> _features;

    /// <summary>
    /// ctor
    /// </summary>
    public ServerOffer(string version, string client, IReadOnlyDictionary<string, JsonElement> features)
    {
        ArgumentNullException.ThrowIfNull(features);

        Version = version;
        Client = client;
        _features = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, arguments) in features)
        {
            if (arguments.ValueKind == JsonValueKind.Object || name is ProxiesFeature or ProxiesV2Feature or InboundAccessFeature
                || name == "xraySources" && arguments.ValueKind == JsonValueKind.Array)
            {
                _features[name] = arguments.Clone();
            }
        }
    }

    /// <summary>
    /// No server of ours.
    /// </summary>
    public static ServerOffer None { get; } = new(string.Empty, string.Empty, new Dictionary<string, JsonElement>());

    /// <summary>
    /// The version of the server.
    /// </summary>
    public string Version { get; }

    /// <summary>
    /// The name the server holds the client under.
    /// </summary>
    public string Client { get; }

    /// <summary>
    /// The arguments of every feature, by name.
    /// </summary>
    public IReadOnlyDictionary<string, JsonElement> Features => _features;

    private OfferedRoutes? _routes;

    public SubscriptionSyncOffer? SubscriptionSync() =>
        Arguments(SubscriptionSyncOffer.Feature) is { } value ? SubscriptionSyncOffer.Read(value) : null;

    public ServerOffer WithFeature(string name, JsonElement? value)
    {
        var features = _features.ToDictionary(StringComparer.Ordinal);
        if (value is { } arguments)
        {
            features[name] = arguments;
        }
        else
        {
            features.Remove(name);
        }

        return new ServerOffer(Version, Client, features);
    }

    public OfferedRoutes? Routes
    {
        get
        {
            if (_routes is null && _features.TryGetValue(OfferedRoutes.Feature, out var raw))
            {
                _routes = OfferedRoutes.Read(raw) ?? OfferedRoutes.Waiting(true);
            }

            return _routes;
        }
    }

    public ServerOffer WithRoutes(OfferedRoutes? routes)
    {
        var features = _features.ToDictionary(StringComparer.Ordinal);
        if (routes is null)
        {
            features.Remove(OfferedRoutes.Feature);
        }
        else
        {
            features[OfferedRoutes.Feature] = JsonSerializer.SerializeToElement(routes, JsonSerializerOptions.Web);
        }

        return new ServerOffer(Version, Client, features) { _routes = routes };
    }

    public bool HasInboundAccess => _features.ContainsKey(InboundAccessFeature);

    public OfferedInboundAccess? InboundAccess =>
        _features.TryGetValue(InboundAccessFeature, out var body) ? OfferedInboundAccess.Read(body) : null;

    /// <summary>
    /// Whether the server publishes a proxy catalog.
    /// </summary>
    public bool HasProxyCatalog => _features.ContainsKey(ProxiesV2Feature) || _features.ContainsKey(ProxiesFeature);

    /// <summary>
    /// The published proxy catalog.
    /// </summary>
    public OfferedProxyCatalog? ProxyCatalog
    {
        get
        {
            var modern = _features.ContainsKey(ProxiesV2Feature);
            var catalog = Arguments(modern ? ProxiesV2Feature : ProxiesFeature) is { } body ? OfferedProxyCatalog.Read(body) : null;
            return catalog?.Version == (modern ? 2 : 1) ? catalog : null;
        }
    }

    /// <summary>
    /// Whether a server of ours answered.
    /// </summary>
    public bool Ours => Version.Length > 0;

    /// <summary>
    /// The TCP port the server takes the tunnel inside a websocket on; zero when it offers none.
    /// </summary>
    public int WebSocketPort =>
        Arguments(WebSocketFeature) is { } arguments
        && arguments.TryGetProperty("port", out var port)
        && port.ValueKind == JsonValueKind.Number
        && port.TryGetInt32(out var number)
        && number is >= 1 and <= 65535
            ? number
            : 0;

    /// <summary>
    /// The path the server takes the tunnel inside a websocket under; empty when it names none.
    /// </summary>
    public string WebSocketPath =>
        Arguments(WebSocketFeature) is { } arguments
        && arguments.TryGetProperty("path", out var path)
        && path.ValueKind == JsonValueKind.String
        && path.GetString() is { Length: > 0 and <= 64 } text
        && text.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_')
            ? text
            : string.Empty;

    /// <summary>
    /// The TCP port the device takes the signal to disconnect on, at its address inside the tunnel; zero when the
    /// server sends none.
    /// </summary>
    public int SignalPort => SignalPortOf(DisconnectFeature);
    public int RoutingSignalPort => SignalPortOf(RoutingFeature);
    public string RoutingRevision => Arguments(RoutingFeature) is { ValueKind: JsonValueKind.Object } arguments
        && Text(arguments, "revision") is { Length: 64 } revision && revision.All(char.IsAsciiHexDigit)
        ? revision : string.Empty;

    private int SignalPortOf(string feature) =>
        Arguments(feature) is { ValueKind: JsonValueKind.Object } arguments
        && arguments.TryGetProperty("port", out var port)
        && port.ValueKind == JsonValueKind.Number
        && port.TryGetInt32(out var number)
        && number is >= 1 and <= 65535
            ? number
            : 0;

    /// <summary>
    /// Whether the server leaves it to the device to take the signal to disconnect or not.
    /// </summary>
    public bool SignalAllowed =>
        SignalPort > 0
        && Arguments(DisconnectFeature) is { } arguments
        && arguments.TryGetProperty("allowed", out var allowed)
        && allowed.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Whether the server lets the config route by none but the routing lists it hands out.
    /// </summary>
    public bool PresetsOnly =>
        _subscriptionLists?.Only ?? (Arguments(PresetsFeature) is { ValueKind: JsonValueKind.Object } arguments
        && Flag(arguments, "only"));

    /// <summary>
    /// When the pass of the speed feature stops answering; the start of time when the server does not measure.
    /// </summary>
    public DateTimeOffset SpeedExpires =>
        Arguments(SpeedFeature) is { } arguments
        && arguments.TryGetProperty("expires", out var when)
        && when.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(when.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var stamp)
            ? stamp
            : DateTimeOffset.MinValue;

    /// <summary>
    /// Returns the arguments of a feature, or null when it is not offered.
    /// </summary>
    public JsonElement? Arguments(string name) =>
        _features.TryGetValue(name, out var arguments) ? arguments : null;

    /// <summary>
    /// Returns where a speed run measures inside the tunnel or beside it; null when the server does not measure.
    /// </summary>
    public SpeedLeg? Speed(bool inside)
    {
        if (Arguments(SpeedFeature) is not { } arguments
            || !arguments.TryGetProperty(inside ? "inside" : "outside", out var leg)
            || leg.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var down = Text(leg, "down");
        var up = Text(leg, "up");

        return down.Length > 0 && up.Length > 0 ? new SpeedLeg(down, up) : null;
    }

    /// <summary>
    /// Returns where the hello answers plain inside the tunnel: an address, not a name, over HTTP; empty where the
    /// server names no such place.
    /// </summary>
    public string Inside()
    {
        if (Arguments(InsideFeature) is not { ValueKind: JsonValueKind.Object } arguments
            || !Uri.TryCreate(Text(arguments, "origin"), UriKind.Absolute, out var origin)
            || origin.Scheme != Uri.UriSchemeHttp
            || !IPAddress.TryParse(origin.Host.Trim('[', ']'), out _))
        {
            return string.Empty;
        }

        return origin.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// Returns the TCP port the services answer on at the host of the server; zero where the server names none.
    /// </summary>
    public int ServicesPort() =>
        Arguments(ServicesFeature) is { ValueKind: JsonValueKind.Object } arguments
        && arguments.TryGetProperty("port", out var port)
        && port.ValueKind == JsonValueKind.Number
        && port.TryGetInt32(out var number)
        && number is >= 1 and <= 65535
            ? number
            : 0;

    /// <summary>
    /// Returns where the services answer inside the tunnel: an address, not a name, over HTTP or HTTPS; empty where
    /// the server names no such place.
    /// </summary>
    public string ServicesInside()
    {
        if (Arguments(ServicesFeature) is not { ValueKind: JsonValueKind.Object } arguments
            || !Uri.TryCreate(Text(arguments, "inside"), UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttp && origin.Scheme != Uri.UriSchemeHttps)
            || !IPAddress.TryParse(origin.Host.Trim('[', ']'), out _))
        {
            return string.Empty;
        }

        return origin.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>
    /// Returns the addresses the signal to disconnect comes from; none when the server names none.
    /// </summary>
    public IReadOnlyList<string> SignalSources() => SignalSourcesOf(DisconnectFeature);
    public IReadOnlyList<string> RoutingSignalSources() => SignalSourcesOf(RoutingFeature);

    private IReadOnlyList<string> SignalSourcesOf(string feature)
    {
        if (Arguments(feature) is not { ValueKind: JsonValueKind.Object } arguments
            || !arguments.TryGetProperty("from", out var from)
            || from.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var sources = new List<string>();
        foreach (var item in from.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(item.GetString()!.Trim(), out var address)
                && !sources.Contains(address.ToString())
                && sources.Count < MaxSignalSources)
            {
                sources.Add(address.ToString());
            }
        }

        return sources;
    }

    /// <summary>
    /// Returns what the server picked for the name servers of the config and where its resolver answers; null when it
    /// says nothing of them.
    /// </summary>
    public OfferedDns? Dns()
    {
        if (Arguments(DnsFeature) is not { } arguments)
        {
            return null;
        }

        return new OfferedDns(Text(arguments, "mode").Trim().ToLowerInvariant(), Addresses(arguments, "servers"), Addresses(arguments, "resolver"));
    }

    /// <summary>
    /// Returns the subscription the server names for the config; null when it names none.
    /// </summary>
    public OfferedSubscription? Subscription()
    {
        if (Arguments(SubscriptionFeature) is not { } arguments)
        {
            return null;
        }

        var url = Text(arguments, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttps && address.Scheme != Uri.UriSchemeHttp))
        {
            return null;
        }

        return new OfferedSubscription(
            url,
            Text(arguments, "revision"),
            Text(arguments, "pin"),
            Text(arguments, "fault"),
            Text(arguments, "detail"),
            Text(arguments, "configurationRevision") is { Length: 64 } mark && mark.All(char.IsAsciiHexDigit) ? mark.ToLowerInvariant() : string.Empty);
    }

    /// <summary>
    /// Returns the first update source.
    /// </summary>
    public OfferedUpdates? Updates() => UpdateFeeds().FirstOrDefault();

    /// <summary>
    /// Lists the update sources in server order.
    /// </summary>
    public IReadOnlyList<OfferedUpdates> UpdateFeeds()
    {
        if (Arguments(UpdatesFeature) is not { } arguments || arguments.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (!arguments.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array)
        {
            return ReadUpdates(arguments) is { } legacy ? [legacy] : [];
        }

        return ReadUpdateFeeds(sources);
    }

    /// <summary>
    /// Reads the update sources embedded in a configuration.
    /// </summary>
    public static IReadOnlyList<OfferedUpdates> UpdateFeedsFromConfig(string? text)
    {
        var payload = ConfigServices.UpdateSourceList(text);
        if (payload.Length is 0 or > 1024 * 1024)
        {
            return [];
        }

        try
        {
            using var document = JsonDocument.Parse(Base64Url.DecodeFromChars(payload));
            return document.RootElement.ValueKind == JsonValueKind.Array ? ReadUpdateFeeds(document.RootElement) : [];
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            Trace.TraceWarning("Could not read the configuration update sources. {0}", ex);
            return [];
        }
    }

    private static IReadOnlyList<OfferedUpdates> ReadUpdateFeeds(JsonElement sources)
    {
        var feeds = new List<OfferedUpdates>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in sources.EnumerateArray().Take(MaxUpdateSources))
        {
            if (item.ValueKind == JsonValueKind.Object && ReadUpdates(item) is { } feed && seen.Add(feed.Url))
            {
                feeds.Add(feed);
            }
        }

        return feeds;
    }

    private static OfferedUpdates? ReadUpdates(JsonElement source)
    {
        if (UpdateSources.Base(Text(source, "url")) is not { } url)
        {
            return null;
        }

        var pin = Text(source, "pin").Trim().ToLowerInvariant();

        return new OfferedUpdates(url, Flag(source, "default"), pin.Length == 64 && pin.All(char.IsAsciiHexDigit) ? pin : string.Empty);
    }

    /// <summary>
    /// Returns the geo sources the server names, the ones of a kind or at an address the client cannot take left out.
    /// </summary>
    public IReadOnlyList<OfferedSource> Sources()
    {
        if (Arguments(SourcesFeature) is not { } arguments
            || !arguments.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var sources = new List<OfferedSource>();
        foreach (var item in items.EnumerateArray().Take(MaxSources))
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var kind = Text(item, "kind").ToLowerInvariant();
            var url = Text(item, "url").Trim();
            if (kind is "geoip" or "geosite"
                && Uri.TryCreate(url, UriKind.Absolute, out var address)
                && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp))
            {
                var mirror = Text(item, "mirror").Trim();
                var pin = Text(item, "pin").Trim().ToLowerInvariant();
                var digest = Text(item, "digest").Trim().ToLowerInvariant();
                var validDigest = digest.Length == 64 && digest.All(char.IsAsciiHexDigit);
                var hasMirror = Uri.TryCreate(mirror, UriKind.Absolute, out var served) && served.UserInfo.Length == 0
                    && (served.Scheme == Uri.UriSchemeHttps || served.Scheme == Uri.UriSchemeHttp && validDigest
                        && served.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6);
                sources.Add(new OfferedSource(Text(item, "name").Trim(), kind, url,
                    hasMirror ? mirror : string.Empty,
                    hasMirror && served!.Scheme == Uri.UriSchemeHttps && pin.Length == 64 && pin.All(char.IsAsciiHexDigit) ? pin : string.Empty,
                    hasMirror && served!.Scheme == Uri.UriSchemeHttp ? digest : string.Empty));
            }
        }

        return sources;
    }

    /// <summary>
    /// Returns the routing lists the server names, each with the rules the client routes by: what goes through the
    /// tunnel, past it or nowhere, by geo key, network, domain or program. Lists without a name are left out.
    /// </summary>
    public IReadOnlyList<OfferedPreset> Presets()
    {
        if (_subscriptionLists is { } assigned)
        {
            return assigned.Presets;
        }

        if (Arguments(PresetsFeature) is not { } arguments
            || !arguments.TryGetProperty("lists", out var lists)
            || lists.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var presets = new List<OfferedPreset>();
        foreach (var list in lists.EnumerateArray().Take(MaxPresets))
        {
            if (Preset(list) is not { } preset
                || presets.Exists(one => string.Equals(one.Name, preset.Name, StringComparison.Ordinal))
                || (preset.Id.Length > 0 && presets.Exists(one => string.Equals(one.Id, preset.Id, StringComparison.Ordinal))))
            {
                continue;
            }

            presets.Add(preset);
        }

        if (Arguments("xrayProfile") is { ValueKind: JsonValueKind.Object } profile)
        {
            var issuer = Text(profile, "issuer");
            var member = Text(profile, "member");
            if (issuer.Length > 0 && member.Length > 0)
            {
                for (var index = 0; index < presets.Count; index++)
                {
                    var item = presets[index];
                    if (item.Id.Length > 0)
                    {
                        var scope = $"xray:{issuer}:{member}:{item.Id}";
                        presets[index] = item with { Id = XrayOrigin.Digest(scope) };
                    }
                }
            }
        }

        return presets;
    }

    /// <summary>
    /// Reads one routing list a server hands out; null when it carries no name the client takes.
    /// </summary>
    public static OfferedPreset? Preset(JsonElement list)
    {
        if (list.ValueKind != JsonValueKind.Object
            || Text(list, "name").Trim() is not { Length: > 0 and <= MaxPresetName } name)
        {
            return null;
        }

        var rules = list.TryGetProperty("rules", out var given) && given.ValueKind == JsonValueKind.Array
            ? given.EnumerateArray()
                .Where(rule => rule.ValueKind == JsonValueKind.String)
                .Select(rule => rule.GetString()!.Trim())
                .Where(IsPresetRule)
                .Take(MaxPresetRules)
                .ToList()
            : [];
        var id = PresetId(Text(list, "id"));
        var source = Text(list, "source").Trim();

        return new OfferedPreset(
            name,
            rules,
            Flag(list, "allUdp"),
            Flag(list, "full"),
            id,
            id.Length > 0 ? When(list, "updated") : null,
            Flag(list, "default"),
            source.Length > MaxPresetSource ? source[..MaxPresetSource] : source,
            Flag(list, "readOnly"));
    }

    /// <summary>
    /// Tells whether another offer settles the tunnel the same way: from a server of ours alike, with the same
    /// websocket.
    /// </summary>
    public bool Settles(ServerOffer other)
    {
        ArgumentNullException.ThrowIfNull(other);

        return Ours == other.Ours
            && SamePolicy(other)
            && PolicyPending == other.PolicyPending
            && Policy?.Revision == other.Policy?.Revision
            && Routes?.Revision == other.Routes?.Revision
            && WebSocketPort == other.WebSocketPort
            && string.Equals(WebSocketPath, other.WebSocketPath, StringComparison.Ordinal)
            && string.Equals(ProxyMeaning(), other.ProxyMeaning(), StringComparison.Ordinal)
            && SettlesInbound(other)
            && SettlesSignals(other);
    }

    public bool SettlesInbound(ServerOffer other) =>
        string.Equals(InboundMeaning(), other.InboundMeaning(), StringComparison.Ordinal);

    public bool SettlesSignals(ServerOffer other) => SignalPort == other.SignalPort
        && SignalAllowed == other.SignalAllowed
        && RoutingSignalPort == other.RoutingSignalPort
        && SignalSources().SequenceEqual(other.SignalSources(), StringComparer.Ordinal)
        && RoutingSignalSources().SequenceEqual(other.RoutingSignalSources(), StringComparer.Ordinal);

    private string InboundMeaning() => !HasInboundAccess ? "absent"
        : InboundAccess is { } access ? string.Join('\n', access.Sources.Order(StringComparer.Ordinal)) : "invalid";

    private string ProxyMeaning()
    {
        if (!HasProxyCatalog)
        {
            return "absent";
        }

        if (ProxyCatalog is not { } catalog)
        {
            return "invalid";
        }

        return JsonSerializer.Serialize(new
        {
            catalog.Version, catalog.Source, catalog.Items,
            PublicKey = catalog.Proof?.PublicKey, Issuer = catalog.Proof?.Issuer,
        });
    }

    /// <summary>
    /// Renders it as JSON.
    /// </summary>
    public string ToPayload()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("server", ServerName);
            writer.WriteString("version", Version);
            writer.WriteString("client", Client);
            writer.WriteStartObject("features");
            foreach (var (name, arguments) in _features)
            {
                writer.WritePropertyName(name);
                arguments.WriteTo(writer);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads it back from JSON; no server of ours when the JSON is not an answer of one.
    /// </summary>
    public static ServerOffer Parse(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return None;
        }

        return Read(Encoding.UTF8.GetBytes(payload)) ?? None;
    }

    /// <summary>
    /// Reads the answer of a server; null when it is not an answer of a server of ours.
    /// </summary>
    public static ServerOffer? Read(ReadOnlySpan<byte> body)
    {
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            var bytes = body.ToArray();
            using var json = JsonDocument.Parse(bytes, options);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !string.Equals(Text(root, "server"), ServerName, StringComparison.Ordinal))
            {
                return null;
            }

            var features = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (root.TryGetProperty("features", out var offered) && offered.ValueKind == JsonValueKind.Object)
            {
                foreach (var feature in offered.EnumerateObject())
                {
                    features[feature.Name] = feature.Value;
                }
            }

            var version = Text(root, "version");

            return new ServerOffer(version.Length > 0 ? version : "0", Text(root, "client"), features);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Reads a list of addresses, the ones that are not addresses left out.
    private static IReadOnlyList<string> Addresses(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var addresses = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && IPAddress.TryParse(item.GetString()!.Trim(), out var address)
                && !addresses.Contains(address.ToString())
                && addresses.Count < MaxDnsServers)
            {
                addresses.Add(address.ToString());
            }
        }

        return addresses;
    }

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? When(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var when)
            ? when.ToUniversalTime()
            : null;

    // An identifier is letters, digits and dashes; anything else reads as a list the server names no identifier of.
    private static string PresetId(string text)
    {
        var id = text.Trim().ToLowerInvariant();

        return id.Length is > 0 and <= MaxPresetId && id.All(letter => char.IsAsciiLetterOrDigit(letter) || letter == '-')
            ? id
            : string.Empty;
    }

    // A rule of an offered list says what it does and names a geo key, a network, a domain or a program, which the
    // device finds itself under an app:<name>.
    private static bool IsPresetRule(string rule)
    {
        var bar = rule.IndexOf('|', StringComparison.Ordinal);
        var colon = rule.IndexOf(':', StringComparison.Ordinal);

        return bar > 0
            && colon > bar + 1
            && colon < rule.Length - 1
            && PresetRoles.Contains(rule[..bar], StringComparer.OrdinalIgnoreCase)
            && PresetKinds.Contains(rule[(bar + 1)..colon], StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// An offer kept for a config and when its server was asked.
/// </summary>
/// <param name="Offer">What the server offered, none when it is not a server of ours or did not answer.</param>
/// <param name="Asked">When the server was asked.</param>
/// <param name="Heard">Whether the services ever answered anything at all.</param>
/// <param name="Waits">How many connects waited in vain for services that never answered.</param>
/// <param name="Misses">How many questions in a row since the offer was kept got no answer that kept it.</param>
/// <param name="Foreign">How many of them in a row the services answered as a server of another kind.</param>
/// <param name="Tried">When the last of them was asked.</param>
public sealed record KeptOffer(
    ServerOffer Offer, DateTimeOffset Asked, bool Heard = true, int Waits = 0, int Misses = 0, int Foreign = 0, DateTimeOffset Tried = default);

/// <summary>
/// Keeps what the servers of the configs offer in the settings of the store, one entry per config.
/// </summary>
public static partial class ServerOfferStore
{
    /// <summary>
    /// The prefix of the setting an offer is kept under.
    /// </summary>
    public const string Prefix = "offer:";

    /// <summary>
    /// Returns the setting the offer of a config is kept under.
    /// </summary>
    public static string Key(string config) => Prefix + config;

    /// <summary>
    /// Returns what the server of a config offers, as kept for the services its text asks.
    /// </summary>
    public static async Task<ServerOffer> ReadAsync(
        IStateStore store,
        string config,
        string? text,
        CancellationToken ct = default)
    {
        var kept = await KeptAsync(store, config, text, ct).ConfigureAwait(false);
        var offer = kept?.Offer ?? ServerOffer.None;
        var member = await PersonalRouteSource.FindProfileAsync(store, config, ct).ConfigureAwait(false);
        if (member?.Profile?.Personal is { } profile)
        {
            offer = offer.ForMember(member, profile, text);
            if (profile.InstallingHash.Length > 0)
            {
                var busy = OfferedRoutes.Waiting(profile.Error.Length > 0);
                return offer.WithRoutes(busy);
            }

            if (profile.RoutePayload.Length > 0)
            {
                var selected = OfferedRoutes.Decode(profile.RoutePayload);
                var matches = text is not null && (member.Profile.AppliedHash == ConfigurationRevision.Of(text)
                    || member.Profile.MatchesVariant(text));
                var routes = matches ? selected : null;
                routes ??= OfferedRoutes.Waiting(true);
                offer = offer.WithRoutes(routes);
            }
        }
        else if (member?.Profile is { RoutePayload.Length: > 0 } routed)
        {
            var matches = text is not null && (routed.AppliedHash == ConfigurationRevision.Of(text)
                || routed.MatchesVariant(text));
            var selected = matches ? OfferedRoutes.Decode(routed.RoutePayload) : null;
            var routes = selected ?? OfferedRoutes.Waiting(true);
            offer = offer.WithRoutes(routes);
        }

        if (member?.Profile is { Personal: null, NativeSettings.Length: > 0 } native && kept?.Offer.Ours != true)
        {
            var policy = ProfilePolicy.Decode(native.NativeSettings);
            var valid = policy is { Protocol: "xray" } && native.Id == "xray-" + policy.Profile
                && text is not null && native.MatchesVariant(text);
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var active = subscriptions.FirstOrDefault(row => row.Name == member.Subscription);
            var pending = !valid || active is not { LastError.Length: 0, Fault.Length: 0, Stale: false };
            offer = offer.WithPolicy(valid ? policy : null, pending);
        }
        else if (kept is { Misses: > 0 } && offer.Policy is { } cached)
        {
            offer = offer.WithPolicy(cached, true);
        }

        if (offer.Routes is null && OfferedRoutes.Required(text))
        {
            var pending = OfferedRoutes.Waiting(kept is not null);
            offer = offer.WithRoutes(pending);
        }

        if (member is { Present: true } && member.Profile is { PresetIds.Length: > 0 } or { Personal: not null })
        {
            return await offer.WithSubscriptionListsAsync(store, member, text, ct).ConfigureAwait(false);
        }

        return offer;
    }

    /// <summary>
    /// Returns what the server of a stored config offers.
    /// </summary>
    public static async Task<ServerOffer> ReadAsync(IStateStore store, string config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);

        return await ReadAsync(store, config, text, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the offer kept for the services a config text asks, null when none was kept for them.
    /// </summary>
    public static async Task<KeptOffer?> KeptAsync(IStateStore store, string config, string? text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);

        var point = await XrayOrigin.TargetAsync(store, config, text, ct).ConfigureAwait(false);
        if (point is null)
        {
            return null;
        }

        return (await ReadBindingAsync(store, config, point, ct).ConfigureAwait(false)).Kept;
    }

    /// <summary>
    /// Returns the matching offer and flags a public profile bound to another target.
    /// </summary>
    public static async Task<(KeptOffer? Kept, bool LinkedTargetChanged)> ReadBindingAsync(
        IStateStore store,
        string config,
        IHelloTarget point,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(point);
        var raw = await store.GetSettingAsync(Key(config), ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return default;
        }

        try
        {
            using var json = JsonDocument.Parse(raw);
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("mark", out var mark))
            {
                return default;
            }

            var hasOffer = root.TryGetProperty("offer", out var body) && body.ValueKind == JsonValueKind.Object;
            var currentMark = point.Mark();
            var previousMark = mark.GetString();
            if (!string.Equals(previousMark, currentMark, StringComparison.Ordinal))
            {
                var linked = hasOffer && body.TryGetProperty("features", out var features)
                    && features.ValueKind == JsonValueKind.Object && features.TryGetProperty(LinkedNodes.Access, out _);
                return (null, linked);
            }

            var offer = hasOffer ? Parse(body) : ServerOffer.None;
            var asked = root.TryGetProperty("asked", out var when) && when.TryGetInt64(out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : DateTimeOffset.MinValue;
            var heard = !root.TryGetProperty("heard", out var answered) || answered.ValueKind != JsonValueKind.False;
            var waits = Count(root, "waits");
            var tried = root.TryGetProperty("tried", out var last) && last.TryGetInt64(out var at)
                ? DateTimeOffset.FromUnixTimeSeconds(at)
                : DateTimeOffset.MinValue;

            var servicesPort = point is ServiceTarget
                ? (await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false))?.ServicesPort ?? 0
                : 0;
            var changed = servicesPort != Count(root, "servicesPort");
            return (new KeptOffer(offer, changed ? DateTimeOffset.MinValue : asked, heard && !changed,
                changed ? 0 : waits, Count(root, "misses"), Count(root, "foreign"), tried), false);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return default;
        }
    }

    /// <summary>
    /// Keeps what the services of a config offered.
    /// </summary>
    public static Task WriteAsync(
        IStateStore store,
        string config,
        IHelloTarget point,
        ServerOffer offer,
        DateTimeOffset asked,
        CancellationToken ct = default) =>
        WriteAsync(store, config, point, offer, asked, true, 0, ct);

    /// <summary>
    /// Keeps what the services of a config offered, or that they never answered and how many connects waited for them.
    /// </summary>
    public static Task WriteAsync(
        IStateStore store,
        string config,
        IHelloTarget point,
        ServerOffer offer,
        DateTimeOffset asked,
        bool heard,
        int waits,
        CancellationToken ct = default)
    {
        var kept = new KeptOffer(offer, asked, heard, waits);
        return KeepAsync(store, config, point, kept, ct);
    }

    /// <summary>
    /// Keeps an offer of a config with what came of the questions after it.
    /// </summary>
    public static async Task KeepAsync(
        IStateStore store,
        string config,
        IHelloTarget point,
        KeptOffer kept,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(point);
        ArgumentNullException.ThrowIfNull(kept);

        var offer = kept.Offer;
        if (offer.Ours && point is ServiceTarget target)
        {
            var (previous, _) = await ReadBindingAsync(store, config, target, ct).ConfigureAwait(false);
            offer = LinkedNodes.Reconcile(offer, previous?.Offer, target, DateTimeOffset.UtcNow);
        }

        var mark = point.Mark();
        var servicesPort = point is ServiceTarget
            ? (await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false))?.ServicesPort ?? 0
            : 0;
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("mark", mark);
            writer.WriteNumber("servicesPort", servicesPort);
            writer.WriteNumber("asked", kept.Asked.ToUnixTimeSeconds());
            if (!kept.Heard)
            {
                writer.WriteBoolean("heard", false);
                writer.WriteNumber("waits", kept.Waits);
            }

            if (kept.Misses > 0)
            {
                writer.WriteNumber("misses", kept.Misses);
                writer.WriteNumber("foreign", kept.Foreign);
                writer.WriteNumber("tried", kept.Tried.ToUnixTimeSeconds());
            }

            writer.WritePropertyName("offer");
            if (offer.Ours)
            {
                using var json = JsonDocument.Parse(offer.ToPayload());
                json.RootElement.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteEndObject();
        }

        await store.SetSettingAsync(Key(config), Encoding.UTF8.GetString(buffer.ToArray()), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Moves the offer of a config onto its new name.
    /// </summary>
    public static async Task MoveAsync(IStateStore store, string oldName, string newName, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return;
        }

        var cache = Cache(store, oldName);
        await cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var raw = await store.GetSettingAsync(Key(oldName), ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(raw))
            {
                await store.SetSettingAsync(Key(newName), raw, ct).ConfigureAwait(false);
            }

            await XrayOrigin.MoveAsync(store, oldName, newName, ct).ConfigureAwait(false);
            await ClearCacheAsync(store, oldName, cache, ct).ConfigureAwait(false);
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    /// <summary>
    /// Forgets the offer and endpoint cache of a config.
    /// </summary>
    public static async Task ForgetAsync(IStateStore store, string config, CancellationToken ct = default)
    {
        await ResetCoreAsync(store, config, null, ct, token =>
            XrayOrigin.MoveAsync(store, config, null, token)).ConfigureAwait(false);
    }

    // Reads a count kept under a name, none where it is missing.
    private static int Count(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count)
            ? Math.Max(count, 0)
            : 0;

    private static ServerOffer Parse(JsonElement body)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            body.WriteTo(writer);
        }

        return ServerOffer.Read(buffer.ToArray()) ?? ServerOffer.None;
    }
}
