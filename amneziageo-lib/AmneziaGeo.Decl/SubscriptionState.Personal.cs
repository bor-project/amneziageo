namespace AmneziaGeo.Decl;

public sealed record PersonalConfirmation(string Endpoint, string AuthorizationEnvelope)
{
    public override string ToString() => nameof(PersonalConfirmation);
}

public sealed record PersonalSubscriptionState(
    string Invitation,
    Guid Device,
    long Version,
    string State,
    string Envelope)
{
    public const string InstallationKey = "personal-installation";
    public long AppliedVersion { get; init; }
    public long ReportedVersion { get; init; }
    public PersonalConfirmation? PendingConfirmation { get; init; }
    public DateTimeOffset? AppliedAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string History { get; init; } = "[]";
    public string? FirstName { get; init; }
    public string ItemErrors { get; init; } = "{}";
    public bool Retry { get; init; }
    public PersonalRoutingCatalog? RoutingCatalog { get; init; }
    public string UsageEnvelope { get; init; } = string.Empty;
    public bool UsageStale { get; init; }
    public string Withdrawals { get; init; } = "{}";

    public override string ToString() => State;
}

public sealed record PersonalProfileState(
    Guid Server,
    string Protocol,
    long Generation,
    string Revision,
    int? Priority)
{
    public string SettingsPayload { get; init; } = string.Empty;
    public string RoutePayload { get; init; } = string.Empty;
    public bool PreserveOrder { get; init; }
    public string CredentialHash { get; init; } = string.Empty;
    public string InstallingHash { get; init; } = string.Empty;
    public string PendingFile { get; init; } = string.Empty;
    public string PendingRevision { get; init; } = string.Empty;
    public long PendingGeneration { get; init; }
    public string Error { get; init; } = string.Empty;

    public override string ToString() => Protocol;
}
