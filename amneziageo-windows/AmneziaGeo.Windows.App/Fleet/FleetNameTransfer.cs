using System.IO;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App.Fleet;

internal sealed record KnownNames(long ListId, IReadOnlyList<DomainResolution> Answers);

internal sealed record NameTransfer(
    IReadOnlyList<DomainResolution> Tunnel,
    IReadOnlyDictionary<IPAddress, RouteVerdict> Decisions)
{
    public IReadOnlyList<DomainResolution> Remember { get; init; } = [];

    public RouteVerdict Verdict(IPAddress address)
    {
        return Decisions.GetValueOrDefault(address);
    }
}

/// <summary>
/// Selects the current owner of recent DNS answers.
/// </summary>
internal static class FleetNameTransfer
{
    internal static async Task<NameTransfer> ReadAsync(
        IStateStore store,
        string tunnel,
        ActiveRoutingListMaterialization current,
        IReadOnlyList<string> peers,
        IReadOnlyList<string> previous,
        KnownNames local,
        int lifetimeSeconds,
        ILogger logger,
        CancellationToken ct,
        bool restoreOnly = false)
    {
        var listId = current.ListId;
        var localRules = new NameRules(current.Domains, current.DirectDomains, current.BlockDomains);
        var owners = new List<FleetLentOwner>();
        var here = new FleetLentOwner(tunnel, localRules);
        owners.Add(here);
        var snapshots = new List<KnownNames> { local };
        var sources = peers.Union(previous, StringComparer.Ordinal);
        foreach (var name in sources)
        {
            if (name == tunnel)
            {
                continue;
            }

            var activeId = await store.GetActiveRoutingListIdAsync(name, ct).ConfigureAwait(false);
            if (activeId != listId)
            {
                continue;
            }

            var active = peers.Contains(name);
            if (active)
            {
                var geo = await store.GetActiveTunnelGeoAsync(name, ct).ConfigureAwait(false);
                if (geo is not null)
                {
                    var owner = FleetLentOwner.From(geo);
                    owners.Add(owner);
                }
            }

            if (restoreOnly)
            {
                continue;
            }

            var known = await RuntimeSnapshotPipe.ReadKnownNamesAsync(name, logger, ct).ConfigureAwait(false);
            if (active && known is null)
            {
                throw new IOException($"The active tunnel {name} has not reported its DNS answers.");
            }

            if (known is null)
            {
                var saved = await store.ListRoutingAnswersAsync(name, listId, ct).ConfigureAwait(false);
                known = new KnownNames(listId, saved);
            }

            snapshots.Add(known);
        }

        var now = DateTimeOffset.UtcNow;
        return Select(tunnel, listId, owners, snapshots, now, lifetimeSeconds);
    }

    internal static NameTransfer Select(
        string tunnel,
        long listId,
        IReadOnlyList<FleetLentOwner> owners,
        IReadOnlyList<KnownNames> snapshots,
        DateTimeOffset now,
        int lifetimeSeconds)
    {
        var latest = new Dictionary<(string Name, AddressFamily Family), DomainResolution>();
        foreach (var snapshot in snapshots)
        {
            if (snapshot.ListId != listId || lifetimeSeconds <= 0)
            {
                continue;
            }

            foreach (var row in snapshot.Answers)
            {
                if (row.ResolvedAt is not { } at || at > now)
                {
                    continue;
                }

                var last = row.LastUsedAt is { } used && used > at && used <= now ? used : at;
                if ((now - last).TotalSeconds >= lifetimeSeconds)
                {
                    continue;
                }

                var host = row.Domain.TrimEnd('.').ToLowerInvariant();
                var groups = row.Ips.GroupBy(FamilyOf);
                foreach (var group in groups)
                {
                    var key = (host, group.Key);
                    if (group.Key == AddressFamily.Unspecified
                        || latest.TryGetValue(key, out var old)
                        && (old.ResolvedAt > at || old.ResolvedAt == at && (old.LastUsedAt ?? at) >= last))
                    {
                        continue;
                    }

                    var ips = group.Distinct().ToArray();
                    latest[key] = new DomainResolution(host, ips, at)
                    {
                        LastUsedAt = last > at ? last : null
                    };
                }
            }
        }

        var paths = new Dictionary<IPAddress, RouteVerdict>();
        var routed = new List<DomainResolution>();
        var remember = new List<DomainResolution>();
        foreach (var row in latest.Values)
        {
            var winner = FleetLentNames.Pick(owners, row.Domain);
            if (winner.Match is not null && winner.Owner != tunnel)
            {
                remember.Add(row);
            }

            if (winner.Owner == tunnel)
            {
                routed.Add(row);
            }
            else if (winner.Match?.Verdict is RouteVerdict.Block or RouteVerdict.Direct)
            {
                foreach (var ip in row.Ips)
                {
                    var address = IPAddress.Parse(ip);
                    if (paths.GetValueOrDefault(address) != RouteVerdict.Block)
                    {
                        paths[address] = winner.Match.Value.Verdict;
                    }
                }
            }
        }

        var accepted = new List<DomainResolution>();
        foreach (var row in routed)
        {
            var ips = new List<string>();
            foreach (var ip in row.Ips)
            {
                var address = IPAddress.Parse(ip);
                if (!paths.ContainsKey(address))
                {
                    ips.Add(ip);
                }
            }

            if (ips.Count > 0)
            {
                var answer = row with { Ips = ips };
                accepted.Add(answer);
            }
        }

        return new NameTransfer(accepted, paths) { Remember = remember };
    }

    private static AddressFamily FamilyOf(string ip)
    {
        if (!IPAddress.TryParse(ip, out var address) || SpecialAddresses.Holds(address))
        {
            return AddressFamily.Unspecified;
        }

        return address.AddressFamily;
    }
}
