using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed record TunnelServices(
    bool Network,
    IReadOnlyList<string> Servers,
    IReadOnlyList<string> Echoes,
    IReadOnlyList<string> Resolvers,
    IReadOnlyList<string> Routed,
    IReadOnlyList<string> Routes,
    SignalPlace? Signal)
{
    internal static TunnelServices Plan(
        string config,
        ServerOffer offer,
        ConfigDns? choice,
        IReadOnlyList<string> local,
        IReadOnlyList<string> lan,
        bool ipv6,
        bool allowSignal,
        bool handlesNames,
        bool carrier,
        bool encrypted,
        bool split = true,
        ServerRoutePlan? serverPlan = null)
    {
        var offered = offer.Dns();
        var configured = WgConfigEditor.GetDns(config);
        var beside = PrivateNetworks.Beside(local);
        var pick = VpnDns.Pick(choice, offered, configured, beside);
        var servers = pick.Network ? lan : TunnelRunner.V4(pick.Servers);
        var echoes = serverPlan is { Resolvers.Length: > 0 } ? serverPlan.Resolvers
            : pick.Network ? TunnelRunner.TunnelResolvers([]) : TunnelRunner.TunnelResolvers(servers);
        var resolvers = pick.Network && lan.Count > 0 ? lan : echoes;
        var naming = !pick.Network && handlesNames;
        var routed = TunnelRunner.RoutedResolvers(echoes, naming, false, carrier);
        if (routed.Count > 0 && encrypted)
        {
            var doh = DohResolver.DefaultAddress.ToString();
            routed = [.. routed, doh];
        }

        routed = [.. routed.Where(address => !beside(address))];
        var signal = TunnelSignal.Of(offer, config, ipv6, allowSignal);
        if (signal is not null && signal.Sources.Any(beside))
        {
            signal = null;
        }

        var routes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var address in routed)
        {
            if (split && IPAddress.TryParse(address, out var resolver))
            {
                routes.Add($"{resolver}/32");
            }
        }

        // Keep the private service hosts reachable on a standby tunnel.
        if (!pick.Network)
        {
            var reachable = PrivateNetworks.Reachable(config);
            var addresses = WgConfigEditor.GetAddresses(config);
            var own = TunnelInbound.Hosts(addresses);
            var inside = PrivateNetworks.InsideLocal(pick.Servers, reachable);
            foreach (var address in inside)
            {
                if (beside(address) || own.Contains(address) || !IPAddress.TryParse(address, out var ip))
                {
                    continue;
                }

                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    routes.Add($"{ip}/32");
                }
                else if (ipv6)
                {
                    routes.Add($"{ip}/128");
                }
            }
        }

        if (signal is not null)
        {
            routes.UnionWith(signal.Routes);
        }

        if (serverPlan is not null)
        {
            routes.UnionWith(serverPlan.Services);
        }

        var hosts = routes.ToList();
        return new TunnelServices(pick.Network, servers, echoes, resolvers, routed, hosts, signal);
    }

    internal IReadOnlyList<string> Pins(bool split)
    {
        if (split)
        {
            return Routes;
        }

        return [.. Routes, .. Routed];
    }

    internal static bool Apply(
        IReadOnlyList<string> previous,
        IReadOnlyList<string> next,
        Func<string, bool> retained,
        Func<IReadOnlyList<string>, bool> allow,
        Func<string, bool> add,
        Action<string> remove,
        Action<IReadOnlyList<string>> withdraw)
    {
        var delta = StandingRanges.Diff(previous, next);
        var added = delta.Added.Where(route => !retained(route)).ToList();
        var removed = delta.Removed.Where(route => !retained(route)).ToList();
        if (added.Count > 0 && !allow(added))
        {
            return false;
        }

        var installed = new List<string>();
        foreach (var route in added)
        {
            if (!add(route))
            {
                foreach (var rollback in installed)
                {
                    remove(rollback);
                }

                withdraw(added);
                return false;
            }

            installed.Add(route);
        }

        foreach (var route in removed)
        {
            remove(route);
        }

        if (removed.Count > 0)
        {
            withdraw(removed);
        }

        return true;
    }
}
