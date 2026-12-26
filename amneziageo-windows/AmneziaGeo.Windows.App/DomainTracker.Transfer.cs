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

            var missing = names.Tunnel.Where(MissingFamily).ToArray();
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

    private bool MissingFamily(DomainResolution answer)
    {
        var ipv6 = answer.Ips[0].Contains(':');
        return !_current.TryGetValue(answer.Domain, out var current)
            || !current.Keys.Any(ip => ip.Contains(':') == ipv6);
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
                if (!_learned.TryGetValue(key, out var saved)
                    || saved.ResolvedAt < answer.ResolvedAt
                    || saved.ResolvedAt == answer.ResolvedAt && (saved.LastUsedAt ?? saved.ResolvedAt) < answer.LastUsedAt)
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
            foreach (var (domain, addresses) in _current)
            {
                var groups = addresses.GroupBy(pair => (Ipv6: pair.Key.Contains(':'), pair.Value.ResolvedAt));
                foreach (var group in groups)
                {
                    var ips = group.Select(pair => pair.Key).ToArray();
                    var last = group.MaxBy(pair => pair.Value.Touched).Value;
                    var usedAt = last.LastUsedAt;
                    if (routing?.LastContact(ips) is { } contact && contact > last.Touched)
                    {
                        var elapsed = contact - Environment.TickCount64;
                        usedAt = DateTimeOffset.UtcNow.AddMilliseconds(elapsed);
                    }

                    var row = new DomainResolution(domain, ips, group.Key.ResolvedAt) { LastUsedAt = usedAt };
                    answers.Add(row);
                }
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
                    if (!IPAddress.TryParse(ip, out var address) || SpecialAddresses.Holds(address))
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
                    if (existing is not null && existing.TryGetValue(ip, out var time))
                    {
                        var contact = row.LastUsedAt ?? row.ResolvedAt;
                        if (row.ResolvedAt is null || row.ResolvedAt < time.ResolvedAt
                            || row.ResolvedAt == time.ResolvedAt && contact <= (time.LastUsedAt ?? time.ResolvedAt))
                        {
                            continue;
                        }
                    }
                    else if (!_staticRoutes.Contains(prefix) && !_services.Contains(prefix))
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
                    set = new Dictionary<string, AddressTime>(StringComparer.Ordinal);
                    _current[row.Domain] = set;
                }

                var at = row.ResolvedAt ?? now;
                var usedAt = row.LastUsedAt;
                var elapsed = (now - (usedAt ?? at)).TotalMilliseconds;
                var touched = ticks - (long)Math.Max(0, elapsed);
                if (set.TryGetValue(ip, out var previous) && previous.Touched > touched)
                {
                    touched = previous.Touched;
                    usedAt = previous.LastUsedAt;
                }

                set[ip] = new AddressTime(at, touched, usedAt);
                TouchExpiryLocked(row.Domain, ip, touched);
                if (previous.ResolvedAt != at)
                {
                    changed.Add(row.Domain);
                }

                if (routing is not null && additions.TryGetValue(prefix, out var address))
                {
                    routing.Adopt([address], touched);
                }
            }

            foreach (var host in changed)
            {
                PersistLocked(host, listId);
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
