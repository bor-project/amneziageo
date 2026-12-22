using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// Chooses the tunnel responsible for a name.
/// </summary>
internal sealed class FleetLentNames
{
    private const string Nothing = "-";
    private readonly IStateStore _store;
    private readonly string _tunnel;
    private readonly ILogger _logger;
    private volatile IReadOnlyList<FleetLentOwner> _owners = [];

    /// <summary>
    /// ctor
    /// </summary>
    public FleetLentNames(IStateStore store, string tunnel, ILogger logger)
    {
        _store = store;
        _tunnel = tunnel;
        _logger = logger;
    }

    /// <summary>
    /// Counts the peers with name rules.
    /// </summary>
    public int Count => _owners.Count;

    /// <summary>
    /// Loads the active name rules of the other tunnels.
    /// </summary>
    public async Task ReloadAsync(CancellationToken ct)
    {
        var owners = new List<FleetLentOwner>();
        var key = TunnelPaths.PeersKey(_tunnel);
        var setting = await _store.GetSettingAsync(key, ct).ConfigureAwait(false);
        var peers = TunnelPaths.Peers(setting);
        foreach (var peer in peers)
        {
            if (string.Equals(peer, _tunnel, StringComparison.Ordinal))
            {
                continue;
            }

            var geo = await _store.GetActiveTunnelGeoAsync(peer, ct).ConfigureAwait(false);
            if (geo is null)
            {
                continue;
            }

            var owner = FleetLentOwner.From(geo);
            if (!owner.Rules.IsEmpty)
            {
                owners.Add(owner);
            }
        }

        _owners = owners;
    }

    /// <summary>
    /// Compares the local rule with active peer rules.
    /// </summary>
    public FleetNameMatch Owner(string name, NameMatch? local)
    {
        return Pick(_owners, name, local);
    }

    /// <summary>
    /// Selects the strongest matching rule across tunnels.
    /// </summary>
    public static FleetNameMatch Pick(
        IReadOnlyList<FleetLentOwner> owners,
        string name,
        NameMatch? local = null)
    {
        var winner = local;
        var tunnel = default(string);
        foreach (var owner in owners)
        {
            if (owner.Rules.Match(name) is not { } match)
            {
                continue;
            }

            if (winner is { } current && !NameRules.Wins(match, current))
            {
                continue;
            }

            winner = match;
            tunnel = match.Verdict == RouteVerdict.Proxy ? owner.Tunnel : null;
        }

        return new FleetNameMatch(winner, tunnel);
    }

    /// <summary>
    /// Asks the selected tunnel to resolve and route a name.
    /// </summary>
    public async Task<IReadOnlyList<string>> CarryAsync(string owner, string name)
    {
        var request = RuntimeSnapshotPipe.Carry(name);
        var answer = await Task.Run(() => RuntimeSnapshotPipe.Send(owner, request, _logger)).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(answer) || answer.Trim() == Nothing)
        {
            return [];
        }

        var options = StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries;
        return answer.Split(',', options);
    }
}

/// <summary>
/// Associates a tunnel with its active name rules.
/// </summary>
internal sealed record FleetLentOwner(string Tunnel, NameRules Rules)
{
    public static FleetLentOwner From(TunnelGeo geo)
    {
        var direct = geo.DirectDomains ?? [];
        var block = geo.BlockDomains ?? [];
        var rules = new NameRules(geo.Domains, direct, block);
        return new FleetLentOwner(geo.Name, rules);
    }
}

/// <summary>
/// Identifies the winning rule and the peer responsible for its DNS lookup.
/// </summary>
internal readonly record struct FleetNameMatch(NameMatch? Match, string? Owner)
{
    public RouteVerdict LocalVerdict => Owner is null ? Match?.Verdict ?? RouteVerdict.None : RouteVerdict.None;
}
