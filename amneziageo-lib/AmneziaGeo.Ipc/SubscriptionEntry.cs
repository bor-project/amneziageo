using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

public sealed record PersonalSubscriptionEntry(
    string State,
    long Version,
    long AppliedVersion,
    long ReportedVersion,
    long AppliedAt,
    IReadOnlyList<PersonalProfileEntry> Profiles)
{
    public long LastSuccessAt { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PersonalUsageEntry? Usage { get; init; }
    public IReadOnlyList<PersonalHistoryEntry> History { get; init; } = [];
}

public sealed record PersonalUsageEntry(
    DateTimeOffset? AsOfUtc,
    bool Complete,
    bool Stale,
    PersonalTraffic Total,
    PersonalTraffic Current,
    IReadOnlyDictionary<Guid, PersonalTraffic> Profiles);

public sealed record PersonalHistoryEntry(
    long At,
    long Version,
    string State,
    string Name,
    string Protocol);

public sealed record PersonalProfileEntry(
    Guid Id,
    string Name,
    string Protocol,
    string State,
    int? Priority,
    string Error)
{
    public string ConfigName { get; init; } = string.Empty;
}

/// <summary>
/// A subscription and what the panel last reported about it, as the agent sees it.
/// </summary>
public sealed record SubscriptionEntry(
    string Name,
    string Url,
    string Title,
    int IntervalHours,
    long Upload,
    long Download,
    long Total,
    // Unix seconds, zero when the panel names no limit.
    long ExpiresAt,
    long CheckedAt,
    string LastError,
    int Configs,
    int Gone,
    // Whether the server holds another revision than the one read last.
    bool Stale = false,
    // The revision the server named last, empty when it named none.
    string Offered = "",
    // Why the server keeps the subscription off, and what the fault is about; empty while it does not.
    string Fault = "",
    string FaultDetail = "")
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PersonalSubscriptionEntry? Personal { get; init; }

    public const string NeedsOriginal = "configuration-needs-original";

    public const string AdoptionConflict = "personal-adoption-conflict";

    public const string ConnectionInterrupted = "subscription-connection-interrupted";

    public const string PersonalUnavailable = "personal-unavailable";

    public const string PersonalRetryLater = "personal-retry-later";

    public static string ErrorMessage(string error) => error switch
    {
        XrayLinkCodec.ImportUnavailableMessageKey => IpcMessage.Key(XrayLinkCodec.ImportUnavailableMessageKey),
        AdoptionConflict => IpcMessage.Key("Personal_AdoptionConflict"),
        NeedsOriginal => IpcMessage.Key("Agent_SubscriptionOriginalRequired"),
        ConnectionInterrupted => IpcMessage.Key("Agent_SubscriptionConnectionInterrupted"),
        PersonalUnavailable => IpcMessage.Key("Personal_Unavailable"),
        PersonalRetryLater => IpcMessage.Key("Personal_RetryLater"),
        _ => error,
    };
}
