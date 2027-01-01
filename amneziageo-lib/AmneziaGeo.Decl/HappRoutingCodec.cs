using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record HappRoutingProfile(OfferedPreset Preset, long? Version, OfferedSource[] Sources)
{
    public bool OwnGeoIp { get; init; }
    public bool OwnGeoSite { get; init; }
}

public sealed record HappRoutingOffer(
    string Body,
    IReadOnlyList<HappRoutingProfile> Profiles,
    bool Withdraw,
    bool Incomplete,
    IReadOnlyList<string> Unsupported);

public sealed record HappRoutingCatalog(string Revision, string Payload);

public static class HappRoutingCodec
{
    private const string Prefix = "happ://routing/";
    private const int MaxProfiles = 32;
    private const int MaxEncodedProfile = 96 * 1024;
    private const int MaxRules = 1024;
    private const long LastUnixSecond = 253402300799;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly string[] UnsupportedFields =
    [
        "DnsHosts", "RemoteDNS", "RemoteDNSType", "RemoteDNSDomain", "RemoteDNSIP",
        "DomesticDNS", "DomesticDNSType", "DomesticDNSDomain", "DomesticDNSIP",
        "FakeDNS", "FakeDNSEnabled", "DomainStrategy", "RouteOrder", "UseChunkFiles"
    ];

    public static HappRoutingOffer Read(
        Uri address,
        string body,
        IReadOnlyList<string> headers)
    {
        var normalized = SubscriptionCodec.UnpackHappBody(body);
        var profiles = new List<HappRoutingProfile>();
        var unknown = new SortedSet<string>(StringComparer.Ordinal);
        var seen = 0;
        var incomplete = false;
        var withdraw = false;
        foreach (var header in headers)
        {
            foreach (var entry in header.AsSpan().EnumerateLines())
            {
                var values = entry.ToString().Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var value in values)
                {
                    Add(value);
                }
            }
        }

        var lines = normalized.Split('\n');
        var clean = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var entry = line.Trim();
            if (entry.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                Add(entry);
            }
            else
            {
                clean.Add(line);
            }
        }

        var text = clean.Count == lines.Length ? body : string.Join('\n', clean);
        return new HappRoutingOffer(text, profiles, withdraw, incomplete, unknown.ToArray());

        void Add(string value)
        {
            if (++seen > MaxProfiles)
            {
                incomplete = true;
                return;
            }

            if (value.Equals(Prefix + "off", StringComparison.OrdinalIgnoreCase))
            {
                profiles.Clear();
                unknown.Clear();
                withdraw = true;
                incomplete = false;
                return;
            }

            var profile = ReadLink(address, value, unknown);
            if (profile is null)
            {
                incomplete = true;
                return;
            }

            var index = profiles.FindIndex(item => item.Preset.Id == profile.Preset.Id);
            if (index < 0)
            {
                profiles.Add(profile);
            }
            else if (!Older(profile, profiles[index]))
            {
                profiles[index] = KeepVersion(profile, profiles[index]);
            }
        }
    }

    public static HappRoutingCatalog? Merge(
        HappRoutingOffer offered,
        string stored,
        DateTimeOffset now)
    {
        var previous = Previous(stored);
        if (previous is null && offered.Profiles.Count == 0)
        {
            return null;
        }

        var updates = offered.Profiles.ToDictionary(profile => profile.Preset.Id, StringComparer.Ordinal);
        var held = new List<HappRoutingProfile>();
        if (previous is not null && !offered.Withdraw)
        {
            foreach (var profile in previous.Profiles)
            {
                if (updates.Remove(profile.Preset.Id, out var next))
                {
                    held.Add(Older(next, profile) ? profile : Update(profile, next, now));
                }
                else if (offered.Incomplete)
                {
                    held.Add(profile);
                }
            }
        }

        foreach (var profile in offered.Profiles)
        {
            if (updates.ContainsKey(profile.Preset.Id) && held.Count < MaxProfiles)
            {
                var preset = profile.Preset with { Updated = now };
                held.Add(profile with { Preset = preset });
            }
        }

        if (held.Count == 0)
        {
            return new HappRoutingCatalog(string.Empty, string.Empty);
        }

        var presets = held.Select(WorkingPreset).OfType<OfferedPreset>().ToArray();
        var sources = held.SelectMany(profile => profile.Sources).DistinctBy(source => (source.Kind, source.Url)).ToArray();
        var unsupported = offered.Incomplete && previous is not null
            ? previous.Unsupported.Concat(offered.Unsupported).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : offered.Unsupported.ToArray();
        var body = new { Happ = true, Presets = presets, Sources = new SourceList(sources), Profiles = held, Unsupported = unsupported };
        var payload = JsonSerializer.Serialize(body, Web);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var revision = SubscriptionCodec.Digest(bytes);
        return new HappRoutingCatalog(revision, payload);
    }

    private static OfferedPreset? WorkingPreset(HappRoutingProfile profile)
    {
        var geoIp = profile.OwnGeoIp || profile.Sources.Any(source => source.Kind == "geoip");
        var geoSite = profile.OwnGeoSite || profile.Sources.Any(source => source.Kind == "geosite");
        var rules = profile.Preset.Rules;
        if (!geoIp && !geoSite)
        {
            return profile.Preset;
        }

        var usable = rules.Where(rule => !HasScopedSource(rule, geoIp, geoSite)).ToArray();
        return usable.Length == 0 && rules.Count > 0 ? null : profile.Preset with { Rules = usable };
    }

    private static bool HasScopedSource(string rule, bool geoIp, bool geoSite)
    {
        var role = rule.IndexOf('|');
        var token = rule.AsSpan(role + 1);
        return (geoIp && token.StartsWith("geoip:", StringComparison.Ordinal))
            || (geoSite && token.StartsWith("geosite:", StringComparison.Ordinal));
    }

    private static HappRoutingProfile Update(
        HappRoutingProfile previous,
        HappRoutingProfile incoming,
        DateTimeOffset now)
    {
        var prior = previous.Preset;
        var offered = incoming.Preset;
        var changed = prior.Name != offered.Name || prior.Full != offered.Full
            || previous.OwnGeoIp != incoming.OwnGeoIp || previous.OwnGeoSite != incoming.OwnGeoSite
            || !prior.Rules.SequenceEqual(offered.Rules) || !previous.Sources.SequenceEqual(incoming.Sources);
        var time = prior.Updated;
        if (changed)
        {
            time = time is { } past && past >= now && past < DateTimeOffset.MaxValue ? past.AddTicks(1) : now;
        }

        var preset = offered with { Updated = time };
        var update = incoming with { Preset = preset };
        return KeepVersion(update, previous);
    }

    private static HappRoutingProfile KeepVersion(HappRoutingProfile incoming, HappRoutingProfile prior) =>
        incoming.Version is null ? incoming with { Version = prior.Version } : incoming;

    private static bool Older(HappRoutingProfile incoming, HappRoutingProfile prior) =>
        incoming.Version is { } next && prior.Version is { } previous && next <= previous;

    private static CatalogState? Previous(string stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        try
        {
            var catalog = JsonSerializer.Deserialize<CatalogState>(stored, Web);
            return catalog is { Happ: true, Profiles: not null, Unsupported: not null } ? catalog : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HappRoutingProfile? ReadLink(
        Uri address,
        string link,
        SortedSet<string> unsupported)
    {
        if (!link.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || link.Length > MaxEncodedProfile + Prefix.Length + 6)
        {
            return null;
        }

        var path = link[Prefix.Length..];
        var separator = path.IndexOf('/');
        if (separator <= 0)
        {
            return null;
        }

        var operation = path[..separator];
        if (!operation.Equals("add", StringComparison.OrdinalIgnoreCase)
            && !operation.Equals("onadd", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var packed = path[(separator + 1)..];
        if (packed is not { Length: > 0 and <= MaxEncodedProfile }
            || !packed.All(character => char.IsAsciiLetterOrDigit(character) || character is '+' or '/' or '-' or '_' or '='))
        {
            return null;
        }

        var bytes = SubscriptionCodec.UnpackHappProfile(packed);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
            using var json = JsonDocument.Parse(bytes, options);
            if (json.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in json.RootElement.EnumerateObject())
            {
                if (!fields.TryAdd(field.Name, field.Value))
                {
                    return null;
                }
            }

            var validity = GlobalProxy(fields);
            var name = Value(fields, "Name")?.Trim();
            if (!fields.ContainsKey("Name"))
            {
                name = "Default";
            }
            if (validity is null || name is not { Length: > 0 and <= ServerOffer.MaxPresetName } || name.Any(char.IsControl)
                || !ReadVersion(fields, out var version))
            {
                return null;
            }

            var rules = new List<string>();
            var known = new HashSet<string>(StringComparer.Ordinal);
            if (!ReadRules(fields, "Block", "block", rules, known, unsupported)
                || !ReadRules(fields, "Direct", "direct", rules, known, unsupported)
                || !ReadRules(fields, "Proxy", "proxy", rules, known, unsupported))
            {
                return null;
            }

            foreach (var field in UnsupportedFields)
            {
                if (fields.ContainsKey(field))
                {
                    unsupported.Add(field);
                }
            }

            var key = $"{address.GetLeftPart(UriPartial.Query)}\n{name.ToUpperInvariant()}";
            var keyBytes = Encoding.UTF8.GetBytes(key);
            var id = SubscriptionCodec.Digest(keyBytes);
            var sources = new List<OfferedSource>();
            AddSource(fields, "Geoipurl", "geoip", id, sources, unsupported);
            AddSource(fields, "Geositeurl", "geosite", id, sources, unsupported);
            var preset = new OfferedPreset(name, rules, false, validity.Value, Id: id);
            var saved = sources.ToArray();
            return new HappRoutingProfile(preset, version, saved)
            {
                OwnGeoIp = !string.IsNullOrWhiteSpace(Value(fields, "Geoipurl")),
                OwnGeoSite = !string.IsNullOrWhiteSpace(Value(fields, "Geositeurl")),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Value(Dictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? GlobalProxy(Dictionary<string, JsonElement> fields)
    {
        if (!fields.TryGetValue("GlobalProxy", out var value))
        {
            return true;
        }

        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetBoolean();
        }

        return value.ValueKind == JsonValueKind.String && bool.TryParse(value.GetString(), out var parsed) ? parsed : null;
    }

    private static bool ReadVersion(Dictionary<string, JsonElement> fields, out long? version)
    {
        version = null;
        if (!fields.TryGetValue("LastUpdated", out var field) && !fields.TryGetValue("LastUpdatedDate", out field)
            || field.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(field.GetString()))
        {
            return true;
        }

        var number = default(long);
        var numeric = field.ValueKind == JsonValueKind.Number ? field.TryGetInt64(out number)
            : field.ValueKind == JsonValueKind.String && long.TryParse(field.GetString(), NumberStyles.None,
                CultureInfo.InvariantCulture, out number);
        if (!numeric || number is <= 0 or > LastUnixSecond)
        {
            return false;
        }

        version = number;
        return true;
    }

    private static bool ReadRules(
        Dictionary<string, JsonElement> fields,
        string prefix,
        string role,
        List<string> rules,
        HashSet<string> known,
        SortedSet<string> unsupported)
    {
        var sites = prefix + "Sites";
        var ranges = prefix + "Ip";
        return ReadArray(fields, sites, role, "geosite", rules, known, unsupported)
            && ReadArray(fields, ranges, role, "geoip", rules, known, unsupported);
    }

    private static bool ReadArray(
        Dictionary<string, JsonElement> fields,
        string field,
        string role,
        string kind,
        List<string> rules,
        HashSet<string> known,
        SortedSet<string> unsupported)
    {
        if (!fields.TryGetValue(field, out var array))
        {
            return true;
        }

        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > MaxRules)
        {
            return false;
        }

        foreach (var row in array.EnumerateArray())
        {
            var raw = row.ValueKind == JsonValueKind.String ? row.GetString()?.Trim() : null;
            var value = raw is { Length: > 0 and <= 256 } && !raw.Any(char.IsControl) ? Rule(raw, kind) : null;
            if (value is null)
            {
                unsupported.Add(field);
                continue;
            }

            var rule = role + "|" + value;
            if (known.Add(rule))
            {
                if (rules.Count == MaxRules)
                {
                    return false;
                }

                rules.Add(rule);
            }
        }

        return true;
    }

    private static string? Rule(string raw, string kind)
    {
        var prefix = kind + ":";
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var tag = raw[prefix.Length..];
            return tag.Length > 0 && tag.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
                ? prefix + tag.ToLowerInvariant() : null;
        }

        if (kind == "geoip")
        {
            if (raw.Contains('%'))
            {
                return null;
            }
            if (IPNetwork.TryParse(raw, out var network))
            {
                return $"cidr:{network}";
            }
            if (IPAddress.TryParse(raw, out var address))
            {
                var width = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
                return $"cidr:{address}/{width}";
            }

            return null;
        }

        var host = raw.StartsWith("domain:", StringComparison.OrdinalIgnoreCase) ? raw["domain:".Length..] : raw;
        return Uri.CheckHostName(host) == UriHostNameType.Dns && !host.Contains('*')
            ? "domain:" + host.ToLowerInvariant() : null;
    }

    private static void AddSource(
        Dictionary<string, JsonElement> fields,
        string field,
        string kind,
        string id,
        List<OfferedSource> sources,
        SortedSet<string> unsupported)
    {
        var url = Value(fields, field);
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        unsupported.Add(field);
        if (url.Length <= 2048 && !url.Any(char.IsControl) && Uri.TryCreate(url, UriKind.Absolute, out var address)
            && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0 && address.Fragment.Length == 0)
        {
            var name = $"happ-{kind}-{id[..12]}";
            sources.Add(new OfferedSource(name, kind, address.AbsoluteUri));
        }
    }

    private sealed record SourceList(OfferedSource[] Items);
    private sealed record CatalogState(bool Happ, HappRoutingProfile[] Profiles, string[] Unsupported);
}

public static partial class SubscriptionCodec
{
    internal static string UnpackHappBody(string body) => Decode(body);

    internal static byte[]? UnpackHappProfile(string value) => TryBase64(value);
}
