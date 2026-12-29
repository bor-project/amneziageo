using System.Net;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record OfferedRoutes(
    string State,
    string Source,
    DateTimeOffset Updated,
    string Revision,
    string[] Addresses,
    string[] Dns,
    bool FakeDns,
    string[] Pools)
{
    public const string Feature = "routes";
    public const string Header = "X-AmneziaGeo-Routes";
    public const string Marker = "# ag-routes: hello";
    public const int Limit = 8 * 1024 * 1024;
    public const string Unavailable = "ServerRoutes_Unavailable";

    public static bool Required(string? text)
    {
        if (text is null || !text.Contains(Marker, StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.Trim().SequenceEqual(Marker))
            {
                return true;
            }
        }

        return false;
    }

    public static OfferedRoutes Waiting(bool failed = false)
    {
        var state = failed ? "failed" : "pending";
        return new OfferedRoutes(state, "hello", default, string.Empty, [], [], false, []);
    }

    public string Encode() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    public static OfferedRoutes? Decode(string? payload)
    {
        if (string.IsNullOrEmpty(payload) || payload.Length > Limit)
        {
            return null;
        }

        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var doc = JsonDocument.Parse(payload, options);
            return Read(doc.RootElement);
        }
        catch (JsonException ex)
        {
            XraySignedMessage.Invalid(ex);
            return null;
        }
    }

    public static OfferedRoutes? Read(JsonElement element)
    {
        var announcement = RouteAnnouncement.Read(element);
        return announcement?.Content();
    }

    public string Digest()
    {
        var addresses = string.Join(',', Addresses);
        var dns = string.Join(',', Dns);
        var pools = string.Join(',', Pools);
        var fake = FakeDns ? "1" : "0";
        var data = string.Join('\n', State, Source, addresses, dns, fake, pools);
        return XraySignedMessage.Digest(data);
    }
}

public sealed record RouteAnnouncement(
    string State,
    string Source,
    DateTimeOffset Updated,
    string Revision,
    string[]? Addresses = null,
    string[]? Dns = null,
    bool? FakeDns = null,
    string[]? Pools = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Compact => Addresses is null && Dns is null && FakeDns is null && Pools is null;

    public static RouteAnnouncement? Read(JsonElement element)
    {
        var result = XraySignedMessage.Parse<RouteAnnouncement>(element);
        return result?.Valid() == true ? result : null;
    }

    public bool Valid() => State is "ready" or "removed" && Source is "inline" or "hello"
        && Updated > DateTimeOffset.UnixEpoch && Updated.Offset == TimeSpan.Zero
        && XraySignedMessage.ValidDigest(Revision) && (Compact || Content() is not null);

    public bool Matches(OfferedRoutes? routes) =>
        routes is not null && routes.Revision == Revision && routes.State == State
        && routes.Source == Source && routes.Updated == Updated;

    public OfferedRoutes? Content()
    {
        if (Addresses is null || Dns is null || FakeDns is null || Pools is null
            || Dns.Length > ServerOffer.MaxDnsServers || Pools.Length > 16
            || FakeDns.Value != (Pools.Length > 0) || FakeDns.Value && Dns.Length == 0
            || State == "removed" && (Addresses.Length != 0 || Dns.Length != 0 || FakeDns.Value)
            || !Addresses.All(Prefix) || !Pools.All(Prefix) || !Dns.All(Address))
        {
            return null;
        }

        var routes = new OfferedRoutes(State, Source, Updated, Revision, Addresses, Dns, FakeDns.Value, Pools);
        return routes.Digest() == Revision ? routes : null;
    }

    private static bool Prefix(string address) =>
        Address(address) || address is { Length: > 0 and <= 64 } && !address.Contains('%')
            && IPNetwork.TryParse(address, out _);

    private static bool Address(string address) =>
        address is { Length: > 0 and <= 64 } && !address.Contains('%') && IPAddress.TryParse(address, out _);
}
