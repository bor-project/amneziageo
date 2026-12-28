namespace AmneziaGeo.Geo;

public interface IPersonalRuntime
{
    bool IsRunning(string name);

    Task WithdrawAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<string> names,
        IReadOnlyList<(string Name, int? Priority)> backups,
        CancellationToken ct);
}

public interface IPersonalRecovery
{
    Task ResumeAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<(string Name, int? Priority)> backups,
        CancellationToken ct);
}

public interface IPersonalPriorities
{
    Task RecommendAsync(
        IReadOnlyList<(string Name, int? Priority)> profiles,
        CancellationToken ct);
}
