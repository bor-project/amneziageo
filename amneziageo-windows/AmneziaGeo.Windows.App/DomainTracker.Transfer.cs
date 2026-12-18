using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class DomainTracker
{
    private readonly Dictionary<(string Domain, bool Ipv6), DomainResolution> _learned = [];

    private async Task RestoreNamesAsync(long listId, CancellationToken ct)
    {
        if (listId <= 0)
        {
            return;
        }

        var saved = await store.ListRoutingAnswersAsync(tunnelName, listId, ct).ConfigureAwait(false);
        if (saved.Count == 0)
        {
            return;
        }

        var current = await store.GetActiveRoutingListMaterializationAsync(tunnelName, ct).ConfigureAwait(false);
        if (current is null || current.ListId != listId)
        {
            return;
        }

        var key = TunnelPaths.PeersKey(tunnelName);
        var setting = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        var peers = TunnelPaths.Peers(setting);
        var known = new KnownNames(listId, saved);
        var lifetime = (int)(Volatile.Read(ref _idleTtlMs) / 1000);
        var names = await FleetNameTransfer.ReadAsync(
            store, tunnelName, current, peers, [], known, lifetime, logger, ct, restoreOnly: true).ConfigureAwait(false);
        var subnets = routes.LocalSubnets();
        var local = PrivateNetworks.AroundLocal(current.Routes, subnets);
        var direct = current.DirectRoutes.Concat(local.Kept).ToArray();
        lock (_lock)
        {
            if (_listApplied || _activeListId != listId)
            {
                return;
            }

            var missing = names.Tunnel.Where(row => !_current.ContainsKey(row.Domain)).ToArray();
            if (!PrepareNames(listId, missing, direct, current.BlockRoutes))
            {
                logger.LogWarning("{Tunnel}: some known addresses could not be restored", tunnelName);
            }

            RememberDecisions(names);
            foreach (var (address, verdict) in names.Decisions)
            {
                if (routing is not null)
                {
                    var currentRange = routing.ClassifyRanges(address);
                    var decision = currentRange == RouteVerdict.Block ? currentRange : verdict;
                    routing.Note(address, decision);
                }
            }
        }
    }

    public void RememberDecisions(NameTransfer names)
    {
        lock (_lock)
        {
            foreach (var answer in names.Remember)
            {
                if (_learned.Count >= MaxLearnedIps)
                {
                    break;
                }

                var ipv6 = answer.Ips[0].Contains(':');
                var key = (answer.Domain, ipv6);
                if (!_learned.TryGetValue(key, out var saved) || saved.ResolvedAt < answer.ResolvedAt)
                {
                    _learned[key] = answer;
                }
            }
        }
    }

    private void RememberAnswer(string domain, IReadOnlyList<string> ips)
    {
        if (_learned.Count >= MaxLearnedIps)
        {
            _learned.Clear();
        }

        var now = DateTimeOffset.UtcNow;
        var families = ips.GroupBy(ip => ip.Contains(':'));
        foreach (var family in families)
        {
            var addresses = family.Distinct().ToArray();
            if (_nameToIps.TryGetValue(domain, out var old))
            {
                var removed = old.Where(ip => ip.Contains(':') == family.Key).Except(addresses).ToArray();
                foreach (var ip in removed)
                {
                    old.Remove(ip);
                    if (_ipToNames.TryGetValue(ip, out var hosts) && hosts.Remove(domain) && hosts.Count == 0)
                    {
                        _ipToNames.Remove(ip);
                    }
                }
            }

            _learned[(domain, family.Key)] = new DomainResolution(domain, addresses, now);
        }
    }

    public KnownNames SnapshotNames()
    {
        lock (_lock)
        {
            var answers = new List<DomainResolution>(_current.Count + _learned.Count);
            var now = Environment.TickCount64;
            var stamp = DateTimeOffset.UtcNow;
            foreach (var (domain, addresses) in _current)
            {
                if (!_touched.TryGetValue(domain, out var seen))
                {
                    continue;
                }

                var last = LastContactLocked(domain, seen);
                var idle = Math.Max(0, now - last);
                var at = stamp.AddMilliseconds(-idle);
                var row = new DomainResolution(domain, [.. addresses], at);
                answers.Add(row);
            }

            answers.AddRange(_learned.Values);
            return new KnownNames(_activeListId, answers);
        }
    }

    public bool PrepareNames(
        long listId,
        IReadOnlyList<DomainResolution> answers,
        IReadOnlyList<string> direct,
        IReadOnlyList<string> blocked)
    {
        if (answers.Count == 0)
        {
            return true;
        }

        var bypass = GeoIpRanges.Build(direct);
        var deny = GeoIpRanges.Build(blocked);
        var excluded = new List<IPNetwork>();
        var exceptions = direct.Concat(blocked);
        foreach (var cidr in exceptions)
        {
            if (!stripV6 && cidr.Contains(':') && IPNetwork.TryParse(cidr, out var network))
            {
                excluded.Add(network);
            }
        }

        lock (_lock)
        {
            var index = EnsureIndex();
            if (index is null)
            {
                return false;
            }

            var requests = new List<(DomainResolution Answer, string Ip, string Prefix)>();
            var additions = new Dictionary<string, IPAddress>(StringComparer.Ordinal);
            foreach (var row in answers)
            {
                _current.TryGetValue(row.Domain, out var existing);
                foreach (var ip in row.Ips)
                {
                    if (existing?.Contains(ip) == true || !IPAddress.TryParse(ip, out var address)
                        || SpecialAddresses.Holds(address))
                    {
                        continue;
                    }

                    if (address.AddressFamily == AddressFamily.InterNetworkV6)
                    {
                        if (stripV6 || excluded.Any(network => network.Contains(address)))
                        {
                            continue;
                        }
                    }
                    else if (!GeoIpRanges.TryToNumeric(address, out var number) || bypass.Contains(number) || deny.Contains(number))
                    {
                        continue;
                    }

                    var prefix = Cidr(address);
                    if (!_staticRoutes.Contains(prefix) && !_services.Contains(prefix))
                    {
                        additions[prefix] = address;
                    }

                    requests.Add((row, ip, prefix));
                }
            }

            var prefixes = additions.Keys.ToArray();
            if (prefixes.Length > 0)
            {
                uapi.FlushWithdrawals();
                if (!uapi.AddAllowedIps(tunnelName, peerPublicKey, prefixes))
                {
                    return false;
                }
            }

            var rejected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (prefix, address) in additions)
            {
                if (!routes.AddTunnelRoute(address, index.Value))
                {
                    rejected.Add(prefix);
                }
            }

            var changed = new HashSet<string>(StringComparer.Ordinal);
            var now = DateTimeOffset.UtcNow;
            var ticks = Environment.TickCount64;
            foreach (var (row, ip, prefix) in requests)
            {
                if (rejected.Contains(prefix))
                {
                    continue;
                }

                if (!_current.TryGetValue(row.Domain, out var set))
                {
                    set = new HashSet<string>(StringComparer.Ordinal);
                    _current[row.Domain] = set;
                }

                set.Add(ip);
                var elapsed = (now - row.ResolvedAt.GetValueOrDefault(now)).TotalMilliseconds;
                var touched = ticks - (long)Math.Max(0, elapsed);
                if (!_touched.TryGetValue(row.Domain, out var prior) || prior < touched)
                {
                    _touched[row.Domain] = touched;
                }

                changed.Add(row.Domain);
            }

            foreach (var host in changed)
            {
                var ips = _current[host].ToArray();
                var at = now.AddMilliseconds(_touched[host] - ticks);
                var snapshot = new DomainResolution(host, ips, at);
                EnqueuePersist(() => store.SaveDomainResolutionAsync(tunnelName, snapshot, listId));
            }

            if (routing is not null)
            {
                foreach (var (row, _, prefix) in requests)
                {
                    if (additions.TryGetValue(prefix, out var address) && !rejected.Contains(prefix))
                    {
                        var last = _touched[row.Domain];
                        routing.Adopt([address], last);
                    }
                }
            }


            if (rejected.Count == 0)
            {
                return true;
            }

            var failed = rejected.ToArray();
            uapi.RemoveAllowedIps(tunnelName, peerPublicKey, failed);
            return false;
        }
    }
}
