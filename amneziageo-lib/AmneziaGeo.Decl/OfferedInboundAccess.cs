using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record OfferedInboundAccess(IReadOnlyList<string> Sources)
{
    public static OfferedInboundAccess? Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1
            || body.TryGetProperty("error", out var error) && (error.ValueKind != JsonValueKind.String || error.GetString()?.Length > 0)
            || !body.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array
            || sources.GetArrayLength() > 4096)
        {
            return null;
        }

        var ranges = new List<string>();
        foreach (var value in sources.EnumerateArray())
        {
            var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            var parts = text?.Split('/');
            if (parts is null || parts.Length > 2 || text!.Length > 64 || text.Contains('%', StringComparison.Ordinal)
                || !IPAddress.TryParse(parts[0], out var address) || IPAddress.IsLoopback(address)
                || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                || address.IsIPv6Multicast || address.IsIPv4MappedToIPv6
                || address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224)
            {
                return null;
            }

            var bits = address.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            if (parts.Length == 2 && (!int.TryParse(parts[1], out var prefix) || prefix != bits))
            {
                return null;
            }

            var range = $"{address}/{bits}";
            if (!ranges.Contains(range, StringComparer.Ordinal))
            {
                ranges.Add(range);
            }
        }

        return new OfferedInboundAccess(ranges);
    }
}
