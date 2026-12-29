namespace AmneziaGeo.Decl;

public sealed record PersonalAdoption(
    SubscriptionMember Target,
    Subscription? Previous,
    SubscriptionMember? Original);

/// <summary>
/// Переносит проверенные привязки одной транзакцией.
/// </summary>
public interface IPersonalAdoptionStore
{
    Task<bool> AdoptAsync(
        Subscription destination,
        IReadOnlyList<PersonalAdoption> adoptions,
        CancellationToken ct);
}
