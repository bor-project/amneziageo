using System.Net;
using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayTunConfiguration
{
    internal static IPNetwork AdapterNetwork { get; } = IPNetwork.Parse("198.18.0.0/17");

    private readonly string _adapter;
    private readonly XrayTunSettings _settings;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayTunConfiguration(string name, XrayTunSettings settings)
    {
        _adapter = TunnelDevice.NameOf(name);
        _settings = settings;

        var bytes = Encoding.UTF8.GetBytes(_adapter);
        var fingerprint = SHA256.HashData(bytes);
        var ipv4 = $"198.18.{fingerprint[0] & 127}.{fingerprint[1]}/32";
        var ipv6 = $"fd6f:fc4b:d976:{fingerprint[2]:x2}{fingerprint[3]:x2}:{fingerprint[4]:x2}{fingerprint[5]:x2}::1/128";
        Addresses = settings.Ipv6 ? [ipv4, ipv6] : [ipv4];
        DefaultRoutes = settings.Ipv6 ? ["0.0.0.0/0", "::/0"] : ["0.0.0.0/0"];
    }

    public IReadOnlyList<string> Addresses { get; }
    public IReadOnlyList<string> DefaultRoutes { get; }

    public string Build(
        XrayClientProfile profile,
        IReadOnlyDictionary<Uri, string> servers,
        IReadOnlyList<string> routes,
        XrayTunOptions options,
        XrayDnsInput? dns)
    {
        var input = new XrayTunInput(_adapter, "AmneziaGeo Wintun", _settings.Mtu, Addresses, routes, "");
        if (profile.Json is { } config)
        {
            return XrayConfigBuilder.BuildImported(input, config, servers, options, dns);
        }

        var host = servers[profile.Endpoint];
        var outbound = profile.Outbound(host);
        return XrayConfigBuilder.Build(input, outbound, options, dns);
    }
}
