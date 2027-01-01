using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record SubscriptionItem(
    string Id,
    string Name,
    string Protocol,
    string Revision,
    Uri Url,
    int Position)
{
    public JsonElement? ClientSettings { get; init; }
    public MixedRoutePart? Routes { get; init; }
    public MixedPresetAssignment? Presets { get; init; }

    public override string ToString() => Id;
}

public static partial class SubscriptionCodec
{
    public static bool IsRevision(string revision, int length) =>
        revision.Length == length && revision.All(char.IsAsciiHexDigitLower);

    public static string Digest(byte[] bytes)
    {
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    public static bool IsMixed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && Format(address) == "mixed";

    public static string Format(Uri address)
    {
        var parts = address.Query.TrimStart('?').Split('&');
        var result = default(string);
        foreach (var part in parts)
        {
            var split = part.Split('=', 2);
            if (Uri.UnescapeDataString(split[0]) != "format")
            {
                continue;
            }

            if (result is not null || split.Length != 2)
            {
                return "invalid";
            }
            result = Uri.UnescapeDataString(split[1]);
        }
        return result ?? string.Empty;
    }

    public static Uri MixedAddress(Uri url)
    {
        var parameters = url.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        var parts = new List<string>();
        var replaced = false;
        foreach (var parameter in parameters)
        {
            var name = parameter.Split('=', 2)[0];
            if (Uri.UnescapeDataString(name) == "format")
            {
                if (replaced)
                {
                    throw InvalidFeed();
                }

                replaced = true;
                parts.Add("format=mixed");
            }
            else
            {
                parts.Add(parameter);
            }
        }

        if (!replaced)
        {
            parts.Add("format=mixed");
        }

        var query = string.Join('&', parts);
        var baseUrl = url.GetLeftPart(UriPartial.Path);
        var target = baseUrl + "?" + query;
        return new Uri(target);
    }

    public static bool SameFeed(string current, string next)
    {
        if (!Uri.TryCreate(current, UriKind.Absolute, out var first)
            || !Uri.TryCreate(next, UriKind.Absolute, out var second)
            || first.UserInfo.Length != 0 || second.UserInfo.Length != 0
            || first.Fragment.Length != 0 || second.Fragment.Length != 0
            || Format(first) is not ("mixed" or "xray") || Format(second) is not ("mixed" or "xray"))
        {
            return false;
        }

        return MixedAddress(first) == MixedAddress(second);
    }

    public static IReadOnlyList<SubscriptionItem> ReadManifest(Uri source, byte[] body) =>
        ReadMixedManifest(source, body, includeRouting: false).Items;

    public static MixedSubscriptionManifest ReadMixedManifest(
        Uri source,
        byte[] body,
        bool includeRouting)
    {
        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var document = JsonDocument.Parse(body, options);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format)
                || format.ValueKind != JsonValueKind.Number || !format.TryGetInt32(out var version) || version != 1
                || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array
                || items.GetArrayLength() is < 1 or > 4096)
            {
                throw InvalidFeed();
            }

            var catalog = includeRouting && root.TryGetProperty("routingCatalog", out var reference)
                ? ReadMixedPart(source, reference, "catalog") : null;
            var result = new List<SubscriptionItem>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var addresses = new HashSet<Uri>();
            foreach (var row in items.EnumerateArray())
            {
                var id = Required(row, "id");
                var protocol = Required(row, "protocol");
                var revision = Required(row, "revision");
                var name = Required(row, "name");
                var target = Required(row, "url");
                if (!ids.Add(id) || !IsMember(id, protocol) || !IsRevision(revision, 64)
                    || !Uri.TryCreate(source, target, out var url) || url.Scheme != source.Scheme
                    || url.IdnHost != source.IdnHost || url.Port != source.Port || url.UserInfo.Length != 0
                    || url.Fragment.Length != 0 || !addresses.Add(url))
                {
                    throw InvalidFeed();
                }

                var item = new SubscriptionItem(id, name, protocol, revision, url, result.Count);
                if (row.TryGetProperty(ProfilePolicy.Feature, out var settings))
                {
                    item = item with { ClientSettings = settings.Clone() };
                }

                if (includeRouting && (row.TryGetProperty("routes", out _) || row.TryGetProperty("presets", out _)))
                {
                    if (catalog is null || item.Url.AbsolutePath != source.AbsolutePath.TrimEnd('/') + "/" + id
                        || item.Url.Query != "?format=mixed&routing=v1"
                        || !row.TryGetProperty("routes", out var routes) || !row.TryGetProperty("presets", out var presets))
                    {
                        throw InvalidFeed();
                    }

                    item = item with { Routes = ReadMixedRoutes(url, routes), Presets = ReadMixedPresets(presets) };
                }

                result.Add(item);
            }

            return new MixedSubscriptionManifest(result, catalog);
        }
        catch (JsonException)
        {
            throw InvalidFeed();
        }
    }

    internal static bool IsMember(string id, string protocol)
    {
        if (protocol == "awg")
        {
            return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                && value > 0 && value.ToString(CultureInfo.InvariantCulture) == id;
        }

        if (protocol != "xray" || !id.StartsWith("xray-", StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = id[5..];
        return Guid.TryParseExact(suffix, "D", out var profile)
            && profile != Guid.Empty && profile.ToString("D") == suffix;
    }

    private static string Required(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value)
            || value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
        {
            throw InvalidFeed();
        }

        return text;
    }

    private static InvalidOperationException InvalidFeed() => new("configuration-update-invalid");

    private static IReadOnlyList<VpnLinkCodec.Imported> ReadJson(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return VpnLinkCodec.TryDecode(text) is { } one ? [one] : [];
            }

            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var result = new List<VpnLinkCodec.Imported>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                var raw = item.GetRawText();
                if (item.ValueKind != JsonValueKind.Object || VpnLinkCodec.TryDecode(raw) is not { } parsed)
                {
                    return [];
                }
                result.Add(parsed);
            }
            return result;
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
