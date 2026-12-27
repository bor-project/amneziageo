using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Orders transport retries after a confirmed tunnel loses its carrier.
/// </summary>
internal sealed class ProxyRecovery
{
    private ProxyReference? _failed;

    internal ProxyReference? Active { get; private set; }

    internal void Connected(ProxyReference? active)
    {
        Active = active;
        _failed = null;
    }

    internal bool HasReserve(IReadOnlyList<ProxyReference>? candidates)
    {
        return Active is not null && candidates is not null && candidates.Any(candidate => candidate != Active);
    }

    internal void Redial(bool switchProxy)
    {
        _failed = switchProxy ? Active : null;
        Active = null;
    }

    internal IReadOnlyList<ProxyReference> Order(IReadOnlyList<ProxyReference> candidates)
    {
        return _failed is null ? candidates : candidates.OrderBy(candidate => candidate == _failed).ToArray();
    }
}
