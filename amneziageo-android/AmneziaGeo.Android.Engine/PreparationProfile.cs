using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Определяет параметры интерфейса до получения маршрутов.
/// </summary>
public sealed record PreparationProfile(
    string Name,
    bool Xray,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Servers,
    int Mtu,
    int LinkSize)
{
    public bool Matches(PreparationProfile other)
    {
        return Name == other.Name
            && Xray == other.Xray
            && Mtu == other.Mtu
            && Addresses.SequenceEqual(other.Addresses)
            && Servers.SequenceEqual(other.Servers);
    }

    public static PreparationProfile Create(
        string name,
        string text,
        ConfigTransport? transport,
        VpnDnsPick dns,
        int? knownSize = null)
    {
        if (XrayClientProfile.IsConfig(text))
        {
            var options = XrayTunSettings.Resolve(transport);
            var addresses = AndroidXrayConfiguration.Addresses(options.Ipv6);
            return new PreparationProfile(name, true, addresses, [AndroidXrayConfiguration.DnsAddress], options.Mtu, 0);
        }

        var ipv6 = Ipv6Plan.Enabled(transport, text);
        var all = WgConfigEditor.GetAddresses(text);
        var selected = all.Where(address => ipv6 || !address.Contains(':')).ToArray();
        if (selected.Length == 0)
        {
            selected = ["192.0.2.1/32"];
        }

        var mode = transport?.MtuMode ?? MtuMode.Auto;
        var endpoint = WgConfigEditor.GetEndpoint(text) ?? string.Empty;
        var measured = knownSize ?? (mode == MtuMode.Auto ? LinkMtu.Towards(endpoint) : 0);
        var link = measured > 0 ? measured : MtuModes.MaxMtu;
        var stored = transport?.Mtu ?? 0;
        var webSocket = transport?.UseWebSocket ?? false;
        var size = MtuPlan.Resolve(mode, stored, text, link, webSocket, ipv6);
        var servers = dns.Network ? [] : DnsServers(dns.Servers);
        return new PreparationProfile(name, false, selected, servers, size, link);
    }

    internal static IReadOnlyList<string> DnsServers(IReadOnlyList<string> picked)
    {
        var servers = new List<string>();
        foreach (var server in picked)
        {
            var value = server.Trim();
            if (IPAddress.TryParse(value, out var parsed)
                && parsed.AddressFamily == AddressFamily.InterNetwork)
            {
                var address = parsed.ToString();
                servers.Add(address);
            }
        }

        if (servers.Count == 0)
        {
            servers.Add("1.1.1.1");
        }

        return servers;
    }
}
