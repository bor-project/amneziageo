using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record MixedSubscriptionManifest(
    IReadOnlyList<SubscriptionItem> Items,
    MixedSubscriptionPart? Catalog);

public sealed record MixedSubscriptionPart(string Revision, Uri Url);

public sealed record MixedRoutePart(
    string State,
    MixedSubscriptionPart? Part = null,
    JsonElement? Data = null);

public sealed record MixedPresetAssignment(string[] Ids, bool Only);

public static partial class SubscriptionCodec
{
    private const string MixedRouting = "routing=v1";
    private const string MixedRoutingQuery = "format=mixed&" + MixedRouting;

    public static Uri MixedRoutingAddress(Uri source)
    {
        var mixed = MixedAddress(source);
        var parameters = mixed.Query.TrimStart('?').Split('&');
        var query = parameters.Where(parameter => !IsRoutingParameter(parameter)).Append(MixedRouting);
        var joined = string.Join('&', query);
        var root = mixed.GetLeftPart(UriPartial.Path);
        var address = root + "?" + joined;
        return new Uri(address);
    }

    private static bool IsRoutingParameter(string parameter)
    {
        var name = parameter.Split('=', 2)[0];
        return Uri.UnescapeDataString(name) == "routing";
    }

    private static MixedSubscriptionPart ReadMixedPart(
        Uri source,
        JsonElement element,
        string part)
    {
        var revision = Required(element, "revision");
        var address = Required(element, "url");
        var query = $"?{MixedRoutingQuery}&part={part}&revision={revision}";
        if (!IsRevision(revision, 64) || !Uri.TryCreate(source, address, out var url)
            || url.Scheme != Uri.UriSchemeHttps || url.IdnHost != source.IdnHost || url.Port != source.Port
            || url.UserInfo.Length != 0 || url.Fragment.Length != 0
            || url.AbsolutePath != source.AbsolutePath || url.Query != query)
        {
            throw InvalidFeed();
        }

        return new MixedSubscriptionPart(revision, url);
    }

    private static MixedRoutePart ReadMixedRoutes(Uri member, JsonElement row)
    {
        var state = Required(row, "state");
        if (state == "removed")
        {
            return new MixedRoutePart(state);
        }

        var source = Required(row, "source");
        var inline = row.TryGetProperty("data", out var data);
        if (state != "ready" || source is not ("inline" or "subscription") || inline != (source == "inline"))
        {
            throw InvalidFeed();
        }

        var part = ReadMixedPart(member, row, "routes");
        var content = inline ? data.Clone() : default(JsonElement?);
        return new MixedRoutePart(state, part, content);
    }

    private static MixedPresetAssignment ReadMixedPresets(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("ids", out var ids)
            || !node.TryGetProperty("only", out var only) || only.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw InvalidFeed();
        }

        var values = ReadStrings(ids);
        var usesOnly = only.GetBoolean();
        if (values.Distinct(StringComparer.Ordinal).Count() != values.Length)
        {
            throw InvalidFeed();
        }

        return new MixedPresetAssignment(values, usesOnly);
    }

    public static IReadOnlySet<string> ReadMixedCatalog(string payload)
    {
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var document = JsonDocument.Parse(payload, options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("presets", out var presets)
                || presets.ValueKind != JsonValueKind.Array || presets.GetArrayLength() > 4096
                || !root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Object
                || !sources.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || !SubscriptionRoutingCatalog.ValidSources(items))
            {
                throw InvalidFeed();
            }

            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var preset in presets.EnumerateArray())
            {
                if (!SubscriptionRoutingCatalog.ValidPreset(preset, result))
                {
                    throw InvalidFeed();
                }
            }

            return result;
        }
        catch (JsonException)
        {
            throw InvalidFeed();
        }
    }

    public static OfferedRoutes ReadMixedRouteContent(byte[]? payload)
    {
        var empty = Array.Empty<string>();
        var updated = DateTimeOffset.UnixEpoch.AddTicks(1);
        if (payload is null)
        {
            var removed = new OfferedRoutes("removed", "inline", updated, string.Empty, empty, empty, false, empty);
            return removed with { Revision = removed.Digest() };
        }

        if (payload.Length > OfferedRoutes.Limit)
        {
            throw InvalidFeed();
        }

        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var document = JsonDocument.Parse(payload, options);
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("addresses", out var addressList)
                || !row.TryGetProperty("dns", out var dnsList) || !row.TryGetProperty("pools", out var poolList)
                || !row.TryGetProperty("fakeDns", out var fake) || fake.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw InvalidFeed();
            }

            var addresses = ReadStrings(addressList);
            var dns = ReadStrings(dnsList);
            var pools = ReadStrings(poolList);
            var fakeDns = fake.GetBoolean();
            var routes = new OfferedRoutes("ready", "inline", updated, string.Empty, addresses, dns, fakeDns, pools);
            var revision = routes.Digest();
            var announcement = new RouteAnnouncement("ready", "inline", updated, revision, addresses, dns, fakeDns, pools);
            return announcement.Content() ?? throw InvalidFeed();
        }
        catch (JsonException)
        {
            throw InvalidFeed();
        }
    }

    private static string[] ReadStrings(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw InvalidFeed();
        }

        var result = new string[array.GetArrayLength()];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 and <= 256 } value)
            {
                throw InvalidFeed();
            }

            result[index++] = value;
        }

        return result;
    }
}
