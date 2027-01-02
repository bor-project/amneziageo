using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

internal static class XrayLegacyOutbound
{
    private enum AccountLocation
    {
        Endpoint,
        RequiredUser,
        OptionalUser,
    }

    private readonly record struct Layout(string Section, AccountLocation Account, string Credential, string[] Fields);

    private static readonly Dictionary<string, Layout> _layouts = new(StringComparer.OrdinalIgnoreCase)
    {
        ["vless"] = new("vnext", AccountLocation.RequiredUser, "id",
            ["id", "flow", "encryption", "level", "email", "seed", "testpre", "testseed"]),
        ["vmess"] = new("vnext", AccountLocation.RequiredUser, "id",
            ["id", "security", "experiments", "level", "email"]),
        ["shadowsocks"] = new("servers", AccountLocation.Endpoint, "password",
            ["method", "password", "level", "email"]),
        ["trojan"] = new("servers", AccountLocation.Endpoint, "password",
            ["password", "level", "email"]),
        ["socks"] = new("servers", AccountLocation.OptionalUser, "user",
            ["user", "pass", "level", "email"]),
        ["http"] = new("servers", AccountLocation.OptionalUser, "user",
            ["user", "pass", "level", "email"]),
    };

    internal static void Normalize(JsonObject outbound)
    {
        if (outbound["protocol"] is not JsonValue protocolValue || !protocolValue.TryGetValue<string>(out var protocol)
            || protocol is null || !_layouts.TryGetValue(protocol, out var layout)
            || outbound["settings"] is not JsonObject settings || HasDuplicateFieldNames(settings))
        {
            return;
        }

        var legacy = settings.FirstOrDefault(field => FieldEquals(field.Key, layout.Section));
        if (legacy.Key is null)
        {
            return;
        }

        var flatAddress = Field(settings, "address");
        if (flatAddress is JsonValue flat && flat.TryGetValue<string>(out var host) && !string.IsNullOrWhiteSpace(host))
        {
            if (!HasTrojanFlow(protocol, settings))
            {
                settings.Remove(legacy.Key);
            }

            return;
        }

        if (flatAddress is not null || legacy.Value is not JsonArray { Count: 1 } endpoints
            || endpoints[0] is not JsonObject endpoint || HasDuplicateFieldNames(endpoint))
        {
            return;
        }

        var address = Field(endpoint, "address");
        var port = Field(endpoint, "port");
        var account = ReadAccount(endpoint, layout);
        if (address is not JsonValue name || !name.TryGetValue<string>(out var addressText)
            || string.IsNullOrWhiteSpace(addressText) || port is not JsonValue portValue
            || !portValue.TryGetValue<int>(out var portNumber) || portNumber is <= 0 or > 65535
            || account is null || HasTrojanFlow(protocol, account)
            || FieldEquals(protocol, "vless") && Field(account, "reverse") is not null)
        {
            return;
        }

        var flatSettings = new JsonObject
        {
            ["address"] = addressText,
            ["port"] = portNumber,
        };
        foreach (var (key, value) in settings)
        {
            if (!layout.Fields.Contains(key, StringComparer.OrdinalIgnoreCase) && !FieldEquals(key, layout.Section)
                && !FieldEquals(key, "address") && !FieldEquals(key, "port")
                && !(FieldEquals(protocol, "vless") && FieldEquals(key, "reverse")))
            {
                flatSettings[key] = value?.DeepClone();
            }
        }

        foreach (var (key, value) in account)
        {
            if (layout.Fields.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                var canonical = key.ToLowerInvariant();
                flatSettings[canonical] = value?.DeepClone();
            }
        }

        outbound["settings"] = flatSettings;
    }

    private static JsonObject? ReadAccount(JsonObject endpoint, Layout layout)
    {
        if (layout.Account == AccountLocation.Endpoint)
        {
            return HasCredential(endpoint, layout.Credential) ? endpoint : null;
        }

        var users = Field(endpoint, "users");
        if (layout.Account == AccountLocation.OptionalUser && users is null or JsonArray { Count: 0 })
        {
            return new JsonObject();
        }

        return users is JsonArray { Count: 1 } accounts && accounts[0] is JsonObject account
            && !HasDuplicateFieldNames(account) && HasCredential(account, layout.Credential) ? account : null;
    }

    private static bool HasCredential(JsonObject account, string field) =>
        Field(account, field) is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text);

    private static bool HasTrojanFlow(string protocol, JsonObject settings) =>
        FieldEquals(protocol, "trojan") && HasCredential(settings, "flow");

    private static JsonNode? Field(JsonObject target, string name) =>
        target.FirstOrDefault(field => FieldEquals(field.Key, name)).Value;

    private static bool FieldEquals(string key, string name) => string.Equals(key, name, StringComparison.OrdinalIgnoreCase);

    private static bool HasDuplicateFieldNames(JsonObject target) =>
        target.Select(field => field.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count() != target.Count;
}
