using System.Net;

namespace AmneziaGeo.Decl;

/// <summary>
/// Адреса для проверки TLS через туннель.
/// </summary>
public sealed record XrayTlsProbe(string Address, string ServerName)
{
    public const int Port = 443;

    public static IReadOnlyList<XrayTlsProbe> Targets { get; } =
    [
        new("1.0.0.1", "cloudflare-dns.com"),
        new("9.9.9.9", "dns.quad9.net"),
    ];

    public IPEndPoint Endpoint()
    {
        var address = IPAddress.Parse(Address);
        return new IPEndPoint(address, Port);
    }

    public static XrayRouteProbe RouteFrom(string source)
    {
        var alternatives = Targets.Skip(1).Select(target => target.Address).ToArray();
        return new XrayRouteProbe(source, Targets[0].Address, Port) { Alternatives = alternatives };
    }
}
