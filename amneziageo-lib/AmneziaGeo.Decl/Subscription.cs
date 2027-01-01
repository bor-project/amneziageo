namespace AmneziaGeo.Decl;

/// <summary>
/// A subscription the library is kept in step with: where it lives, what the panel reports about it and when
/// it was last read.
/// </summary>
/// <param name="Revision">The mark of what the last reading brought, empty when the panel names none.</param>
/// <param name="Offered">The mark the server of a config named last, empty when it named none.</param>
/// <param name="Pin">The SHA-256 of the certificate the server named for the address, empty for none.</param>
/// <param name="FromHello">Whether the server of a config named the address, not the user.</param>
/// <param name="Fault">Why the server of a config keeps the subscription off: a certificate not every client takes;
/// empty while it does not.</param>
/// <param name="FaultDetail">The date, the name or the authority the fault is about.</param>
public sealed record Subscription(
    string Name,
    string Url,
    string Title = "",
    int IntervalHours = 0,
    long Upload = 0,
    long Download = 0,
    long Total = 0,
    DateTimeOffset? Expires = null,
    DateTimeOffset? CheckedAt = null,
    string LastError = "",
    string Revision = "",
    string Offered = "",
    string Pin = "",
    bool FromHello = false,
    string Fault = "",
    string FaultDetail = "",
    DateTimeOffset? LinkedAppliedAt = null)
{
    /// <summary>
    /// Whether the server holds another revision than the one read last.
    /// </summary>
    public bool Stale => Personal is not null
        ? Personal.Version != Personal.AppliedVersion
        : Offered.Length > 0 && (Revision.Length > 0 || FromHello && SubscriptionCodec.IsRevision(Offered, 32))
            && !string.Equals(Revision, Offered, StringComparison.Ordinal);

    [System.Text.Json.Serialization.JsonIgnore]
    public PersonalSubscriptionState? Personal { get; init; }

    public string CacheScope { get; init; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string RoutingCatalogRevision { get; init; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string RoutingCatalogPayload { get; init; } = string.Empty;

    public override string ToString() => Name;
}

/// <summary>
/// A configuration a subscription brought in: the node it stands for and the name it took locally. Present is
/// false once the subscription stops offering that node.
/// </summary>
public sealed record SubscriptionMember(string Subscription, string Remark, string ConfigName, bool Present = true)
{
    public SubscriptionProfile? Profile { get; init; }
    public string MemberId => Profile?.Id ?? string.Empty;
    public string Issuer => Profile?.Issuer ?? string.Empty;
    public string SourceId => Profile?.SourceId ?? string.Empty;
    public string Variants => Profile?.Variants ?? string.Empty;

    public override string ToString() => ConfigName;
}

public sealed record SubscriptionProfile(string Id, int Position)
{
    public string Issuer { get; init; } = string.Empty;
    public string SourceId { get; init; } = string.Empty;
    public string Variants { get; init; } = string.Empty;
    public string AnnouncedHash { get; init; } = string.Empty;
    public string InitialHash { get; init; } = string.Empty;
    public string NativeSettings { get; init; } = string.Empty;
    public string FileRevision { get; init; } = string.Empty;
    public string RouteRevision { get; init; } = string.Empty;
    public string RoutePayload { get; init; } = string.Empty;
    public string PresetIds { get; init; } = string.Empty;
    public bool OnlyPresets { get; init; }
    public string AppliedHash { get; init; } = string.Empty;
    public PersonalProfileState? Personal { get; init; }
    public string Allowed { get; init; } = string.Empty;

    public bool MatchesVariant(string text)
    {
        if (Variants.Length == 0)
        {
            return false;
        }

        var fingerprint = XrayHelloVerifier.Fingerprint(text);
        return fingerprint.Length > 0 && Variants.Split('\n')
            .Any(variant => XrayHelloVerifier.Fingerprint(variant) == fingerprint);
    }

    public override string ToString() => Id;
}

public interface ISubscriptionBatchStore
{
    Task<bool> ReplaceSubscriptionAsync(
        Subscription? expected,
        Subscription? next,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after,
        CancellationToken ct);
}
