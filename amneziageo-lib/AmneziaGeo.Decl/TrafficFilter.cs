using System.Globalization;
using System.Net;

namespace AmneziaGeo.Decl;

public enum TrafficProtocol : byte
{
    Any,
    Tcp = 6,
    Udp = 17,
}

public sealed record TrafficFilter(TrafficProtocol Protocol, ushort FromPort, ushort ToPort, string Target)
{
    public const string Prefix = "flow=";

    public static IReadOnlyList<TrafficFilter> ReadBlocked(IEnumerable<GeoRule> rules)
    {
        var filters = new List<TrafficFilter>();
        foreach (var rule in rules)
        {
            if (rule.Kind == GeoRuleKind.App && rule.Role == RouteRole.Block
                && TryRead(rule.Value, out var filter))
            {
                filters.Add(filter);
            }
        }

        return filters;
    }

    public static bool TryRead(string value, out TrafficFilter filter)
    {
        filter = null!;
        if (!value.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var fields = value[Prefix.Length..].Split(';', 3);
        if (fields.Length != 3 || !Enum.TryParse<TrafficProtocol>(fields[0], true, out var protocol)
            || !TryCreate(protocol, fields[1], fields[2], out filter))
        {
            return false;
        }

        return true;
    }

    public static bool TryCreate(TrafficProtocol protocol, string port, string target, out TrafficFilter filter)
    {
        filter = null!;
        if (!Enum.IsDefined(protocol) || target.Length > 1024 || target.Any(char.IsControl) || !Supported(target))
        {
            return false;
        }

        var limits = port.Trim().Split('-', 2, StringSplitOptions.TrimEntries);
        var low = (ushort)0;
        var high = (ushort)0;
        if (limits[0].Length != 0)
        {
            if (!ushort.TryParse(limits[0], NumberStyles.None, CultureInfo.InvariantCulture, out low) || low == 0)
            {
                return false;
            }

            high = low;
            if (limits.Length == 2 && (!ushort.TryParse(limits[1], NumberStyles.None, CultureInfo.InvariantCulture, out high) || high < low))
            {
                return false;
            }
        }
        else if (limits.Length == 2 || protocol == TrafficProtocol.Any)
        {
            return false;
        }

        filter = new TrafficFilter(protocol, low, high, target);
        return true;
    }

    public string PortText => FromPort == 0 ? string.Empty : FromPort == ToPort
        ? FromPort.ToString(CultureInfo.InvariantCulture)
        : FormattableString.Invariant($"{FromPort}-{ToPort}");

    public string Write()
    {
        var protocol = Protocol.ToString().ToLowerInvariant();
        return $"{Prefix}{protocol};{PortText};{Target}";
    }

    private static bool Supported(string target)
    {
        if (target == "any")
        {
            return true;
        }

        if (target.StartsWith("cidr:", StringComparison.Ordinal))
        {
            var value = target[5..];
            return IPNetwork.TryParse(value, out _) || IPAddress.TryParse(value, out _);
        }

        if (!target.StartsWith("app:", StringComparison.Ordinal))
        {
            return false;
        }

        var separator = target.IndexOf('=');
        return separator > 4 && separator < target.Length - 1
            && target[4..separator] is "name" or "path" or "dir" or "pkg";
    }
}
