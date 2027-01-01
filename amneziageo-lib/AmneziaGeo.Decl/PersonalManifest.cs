using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

public sealed record PersonalManifest(
    Guid Issuer,
    string SigningKey,
    Guid Subscription,
    Guid Device,
    long Version,
    string State,
    string Title,
    string[] Mirrors,
    PersonalItem[] Items,
    PersonalWithdrawal[] Revoked)
{
    internal const string Usage = "personal-subscription-v2";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PersonalCatalogStamp? RoutingCatalog { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Protocol { get; init; }

    [JsonRequired]
    public string Purpose { get; init; } = Usage;

    [JsonRequired]
    public int Format { get; init; } = 2;

    public override string ToString() => Subscription.ToString("D");
}

public sealed record PersonalItem(
    Guid Id,
    Guid Server,
    string Protocol,
    long Generation,
    int Order,
    int? Priority,
    string State,
    [param: AllowNull] string Name,
    string? Revision,
    string? Url)
{
    public string Name { get; init; } = Name ?? string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyMember { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RouteAnnouncement? Routes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public System.Text.Json.JsonElement? ClientSettings { get; init; }

    public override string ToString() => Id.ToString("D");
}

public sealed record PersonalWithdrawal(Guid Id, long Generation);
