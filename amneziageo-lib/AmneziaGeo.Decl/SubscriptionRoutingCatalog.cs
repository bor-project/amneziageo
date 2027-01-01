using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record SubscriptionLists(string Config, OfferedPreset[] Presets, bool Only)
{
    public Dictionary<string, string> PreviousIds { get; init; } = new(StringComparer.Ordinal);
}

public sealed class SubscriptionRoutingCatalog
{
    private const string Prefix = "sub-";
    private readonly Dictionary<string, OfferedPreset> _presets;
    private readonly string _origin;
    private readonly bool _personal;
    private readonly bool _only;
    public bool External { get; }
    public IReadOnlyList<OfferedSource> Sources { get; }

    /// <summary>
    /// ctor
    /// </summary>
    private SubscriptionRoutingCatalog(
        Dictionary<string, OfferedPreset> presets,
        IReadOnlyList<OfferedSource> sources,
        string origin,
        bool personal,
        bool only,
        bool external)
    {
        _presets = presets;
        Sources = sources;
        _origin = origin;
        _personal = personal;
        _only = only;
        External = external;
    }

    public static bool Owns(string id) =>
        id.Length == ServerOffer.MaxPresetId && id.StartsWith(Prefix, StringComparison.Ordinal);

    internal static bool ValidPreset(JsonElement list, HashSet<string> ids)
    {
        if (ServerOffer.Preset(list) is not { Id.Length: > 0 } preset
            || !list.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array
            || rules.GetArrayLength() != preset.Rules.Count || !ids.Add(preset.Id))
        {
            return false;
        }

        foreach (var field in list.EnumerateObject())
        {
            if (field.Name is "default" or "allUdp" or "full" or "readOnly"
                && field.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool ValidSources(JsonElement items)
    {
        if (items.GetArrayLength() > ServerOffer.MaxSources)
        {
            return false;
        }

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || name.GetString() is not { Length: > 0 }
                || !item.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
                || kind.GetString() is not ("geoip" or "geosite")
                || !item.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var text = url.GetString();
            if (!Uri.TryCreate(text, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")
                || address.UserInfo.Length > 0 || address.Fragment.Length > 0)
            {
                return false;
            }

            if (item.TryGetProperty("digest", out var hash) && hash.ValueKind != JsonValueKind.Null
                && (hash.ValueKind != JsonValueKind.String || hash.GetString() is not { Length: 64 } digest
                    || !digest.All(char.IsAsciiHexDigit)))
            {
                return false;
            }
        }

        return true;
    }

    public static SubscriptionRoutingCatalog? Read(Subscription source)
    {
        var personal = source.Personal?.RoutingCatalog;
        if (personal?.Stamp.State == "removed")
        {
            return new SubscriptionRoutingCatalog([], [], string.Empty, true, false, false);
        }

        var payload = personal?.Payload ?? source.RoutingCatalogPayload;
        if (payload.Length == 0)
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(payload);
        var revision = personal?.Stamp.Revision ?? source.RoutingCatalogRevision;
        if (SubscriptionCodec.Digest(bytes) != revision
            || !Uri.TryCreate(source.Url, UriKind.Absolute, out var address))
        {
            throw new InvalidDataException("Invalid routing catalog.");
        }

        var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
        using var document = JsonDocument.Parse(bytes, options);
        var root = document.RootElement;
        var external = personal is null && root.TryGetProperty("happ", out var happ) && happ.ValueKind == JsonValueKind.True;
        var group = root.GetProperty("presets");
        var lists = personal is null ? group : group.GetProperty("lists");
        var only = personal is not null && group.GetProperty("only").GetBoolean();
        var presets = new Dictionary<string, OfferedPreset>(StringComparer.OrdinalIgnoreCase);
        foreach (var list in lists.EnumerateArray())
        {
            var preset = ServerOffer.Preset(list);
            if (preset is { Updated: null } && personal is not null)
            {
                preset = preset with { Updated = personal.Stamp.Updated };
            }

            if (preset is not { Id.Length: > 0 } || !presets.TryAdd(preset.Id, preset))
            {
                throw new InvalidDataException("Invalid routing preset.");
            }
        }

        var origin = address.GetLeftPart(UriPartial.Authority);
        var sources = external ? [] : ReadSources(root);
        return new SubscriptionRoutingCatalog(presets, sources, origin, personal is not null, only, external);
    }

    public SubscriptionLists? For(SubscriptionMember member, string? text)
    {
        if (!member.Present || text is null)
        {
            return null;
        }

        var profile = member.Profile;
        if (External)
        {
            if (profile is not null || !XrayClientProfile.IsConfig(text))
            {
                return null;
            }
        }
        else if (profile is null || _personal != (profile.Personal is not null)
            || profile.Personal is { InstallingHash.Length: > 0 }
            || profile.AppliedHash != ConfigurationRevision.Of(text) && !profile.MatchesVariant(text)
            || !_personal && profile.PresetIds.Length == 0)
        {
            return null;
        }

        var ids = _personal || External ? _presets.Keys.ToArray()
            : JsonSerializer.Deserialize<string[]>(profile!.PresetIds) ?? throw new InvalidDataException("Missing preset assignments.");
        var selected = new List<OfferedPreset>();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var publisher = _personal ? member.Issuer : _origin;
        foreach (var id in ids)
        {
            if (!_presets.TryGetValue(id, out var preset))
            {
                throw new InvalidDataException("Unknown routing preset.");
            }

            var scope = $"{(External ? "happ" : "panel")}\n{publisher}\n{preset.Id}";
            var digest = XrayOrigin.Digest(scope);
            var key = Prefix + digest[..(ServerOffer.MaxPresetId - Prefix.Length)];
            if (!External)
            {
                aliases[preset.Id] = key;
                if (member.Issuer.Length > 0)
                {
                    var previous = $"xray:{member.Issuer}:{member.MemberId}:{preset.Id}";
                    var signed = XrayOrigin.Digest(previous);
                    aliases[signed] = key;
                }
            }

            var item = preset with
            {
                Id = key,
                Source = member.ConfigName,
                Default = !External && preset.Default,
                ReadOnly = !External && preset.ReadOnly,
            };
            selected.Add(item);
        }

        var required = selected.Count > 0 && !External && (_personal ? _only : profile!.OnlyPresets);
        var items = selected.ToArray();
        return new SubscriptionLists(member.ConfigName, items, required) { PreviousIds = aliases };
    }

    private static IReadOnlyList<OfferedSource> ReadSources(JsonElement root)
    {
        var raw = root.GetProperty("sources");
        var offer = ServerOffer.None.WithFeature(ServerOffer.SourcesFeature, raw);
        var sources = offer.Sources();
        var items = raw.GetProperty("items");
        if (items.GetArrayLength() != sources.Count)
        {
            throw new InvalidDataException("Invalid routing source.");
        }

        var result = new List<OfferedSource>();
        foreach (var source in sources)
        {
            var item = items[result.Count];
            var digest = item.TryGetProperty("digest", out var hash) && hash.ValueKind == JsonValueKind.String
                ? hash.GetString() : null;
            var checkedSource = digest is { Length: 64 } && digest.All(char.IsAsciiHexDigit)
                ? source with { Digest = digest } : source;
            result.Add(checkedSource);
        }

        return result;
    }
}
