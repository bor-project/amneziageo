using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AmneziaGeo.Routing;

/// <summary>
/// Builds the Linux output and forwarding policy for a tunnel handoff.
/// </summary>
public static class VpnHandoffRules
{
    public const string Table = "amneziageo_handoff";
    public const string AgentGroup = "/system.slice/amneziageo-agent.service";
    private const string Prefix = "amneziageo-handoff-";

    public static bool ValidDevice(string device) =>
        device.Length is >= 1 and <= 15 && device.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.');

    public static string? PrivateGroup(string? parent, Guid id)
    {
        if (parent is null || parent != "/" && !ValidPath(parent))
        {
            return null;
        }

        var root = parent.TrimEnd('/');
        return $"{root}/{Prefix}{id:N}";
    }

    public static IPAddress[] Resolvers(string text)
    {
        var addresses = new HashSet<IPAddress>();
        foreach (var line in text.Split('\n'))
        {
            var words = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length < 2 || !words[0].Equals("nameserver", StringComparison.OrdinalIgnoreCase)
                || !IPAddress.TryParse(words[1], out var address))
            {
                continue;
            }

            var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            if (!IPAddress.IsLoopback(ip) && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.IPv6Any))
            {
                addresses.Add(ip);
            }
        }

        return [.. addresses];
    }

    public static string Build(
        string device,
        IReadOnlySet<IPEndPoint> destinations,
        IReadOnlySet<IPEndPoint> httpsOnly,
        string? group,
        IReadOnlyList<IPAddress> resolvers)
    {
        if (!ValidDevice(device))
        {
            throw new ArgumentException("Invalid tunnel device", nameof(device));
        }

        var dns = new StringBuilder();
        var services = new StringBuilder();
        var owner = SocketOwner(group);
        if (owner is not null)
        {
            foreach (var address in resolvers)
            {
                Append(dns, owner, address, 53, false);
            }
        }

        foreach (var point in destinations)
        {
            var tcpOnly = httpsOnly.Contains(point);
            if (point.Port != 53)
            {
                Append(services, "meta skuid 0", point.Address, point.Port, tcpOnly);
            }
            else if (owner is not null)
            {
                Append(dns, owner, point.Address, point.Port, tcpOnly);
            }
        }

        var script = $$"""
            add table inet {{Table}}
            flush table inet {{Table}}
            table inet {{Table}} {
                chain guard {
                    type filter hook output priority -5; policy drop;
                    oifname { "lo", "{{device}}" } accept
                    {{dns}}
                    meta l4proto { tcp, udp } th dport 53 drop
                    ct direction reply accept
                    udp sport 68 udp dport 67 accept
                    udp sport 546 udp dport 547 accept
                    meta l4proto ipv6-icmp icmpv6 type { nd-neighbor-solicit, nd-neighbor-advert, nd-router-solicit } accept
                    {{services}}
                }
                chain passing {
                    type filter hook forward priority -5; policy drop;
                    oifname "{{device}}" accept
                    ct direction reply accept
                }
            }
            """;
        return script.ReplaceLineEndings("\n");
    }

    private static void Append(
        StringBuilder text,
        string owner,
        IPAddress address,
        int port,
        bool tcpOnly)
    {
        var family = address.AddressFamily == AddressFamily.InterNetworkV6 ? "ip6" : "ip";
        var bytes = address.GetAddressBytes();
        var ip = new IPAddress(bytes);
        var protocol = tcpOnly ? "tcp" : "{ tcp, udp }";
        text.AppendLine(CultureInfo.InvariantCulture,
            $"{owner} {family} daddr {ip} meta l4proto {protocol} th dport {port} accept");
    }

    private static string? SocketOwner(string? path)
    {
        if (path is null || !ValidPath(path))
        {
            return null;
        }

        var segments = path[1..].Split('/');
        var last = segments[^1];
        if (path != AgentGroup && (!last.StartsWith(Prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(last[Prefix.Length..], "N", out _)))
        {
            return null;
        }

        var relative = path[1..];
        var level = segments.Length.ToString(CultureInfo.InvariantCulture);
        return $"meta skuid 0 socket cgroupv2 level {level} \"{relative}\"";
    }

    private static bool ValidPath(string path)
    {
        if (!path.StartsWith('/') || path.Length > 4095)
        {
            return false;
        }

        var segments = path[1..].Split('/');
        return segments.Length <= 255 && segments.All(part => part is not ("" or "." or "..")
            && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '@'));
    }
}
