using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal static class VpnDialProfile
{
    private sealed record VpnTransport(string PresharedKey, Dictionary<string, string> Obfuscation, string Digest);

    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "Jc", "Jmin", "Jmax", "S1", "S2", "S3", "S4", "H1", "H2", "H3", "H4",
        "I1", "I2", "I3", "I4", "I5", "HeaderProtectionKey", "ContentPaddingAddition",
        "RekeyAfterTime", "RekeyTimeout", "RejectAfterTime", "KeepaliveTimeout",
        "MaxHandshakeAttempts", "RandomTrailers", "DisableCookies",
    };

    internal static async Task<string?> ResolveAsync(ServiceTarget point, LinkedProfile profile, ProfileStamp stamp,
        Func<Task<JsonElement?>> ask, CancellationToken ct)
    {
        var privateKey = Curve25519.Bytes(point.PrivateKey);
        var shared = Curve25519.Product(privateKey, Curve25519.Bytes(point.ServerKey));
        CryptographicOperations.ZeroMemory(privateKey);
        try
        {
            if (shared.AsSpan().IndexOfAnyExcept((byte)0) < 0
                || await ask().ConfigureAwait(false) is not { } reply
                || reply.Deserialize<VpnTransport>(LinkedProfileReader.Json) is not { } transport
                || transport.Digest != stamp.Digest
                || transport.PresharedKey.Length > 0 && !Curve25519.IsKey(transport.PresharedKey))
            {
                return null;
            }

            ct.ThrowIfCancellationRequested();
            var binding = HMACSHA256.HashData(shared, Encoding.UTF8.GetBytes("profile-keys-v1:" + transport.PresharedKey));
            if (!CryptographicOperations.FixedTimeEquals(binding, Convert.FromHexString(stamp.Binding)))
            {
                return null;
            }

            return Render(point, profile, transport);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(shared);
        }
    }

    private static string? Render(ServiceTarget point, LinkedProfile profile, VpnTransport transport)
    {
        var lines = new List<string>
        {
            "[Interface]",
            "PrivateKey = " + point.PrivateKey,
            "Address = " + string.Join(", ", profile.Addresses),
        };
        if (profile.Dns.Length > 0)
        {
            lines.Add("DNS = " + string.Join(", ", profile.Dns));
        }

        if (profile.Mtu > 0)
        {
            lines.Add(FormattableString.Invariant($"MTU = {profile.Mtu}"));
        }

        foreach (var (key, value) in transport.Obfuscation)
        {
            if (!Fields.Contains(key) || string.IsNullOrWhiteSpace(value)
                || key == "HeaderProtectionKey" && !Curve25519.IsKey(value)
                || value.Any(character => character is '#' or '\u2028' or '\u2029' || char.IsControl(character)))
            {
                return null;
            }

            lines.Add($"{key} = {value}");
        }

        lines.Add("[Peer]");
        lines.Add("PublicKey = " + profile.ServerPublicKey);
        if (transport.PresharedKey.Length > 0)
        {
            lines.Add("PresharedKey = " + transport.PresharedKey);
        }

        lines.Add("Endpoint = " + point);
        if (profile.AllowedIps.Length > 0)
        {
            lines.Add("AllowedIPs = " + string.Join(", ", profile.AllowedIps));
        }

        lines.Add(FormattableString.Invariant($"PersistentKeepalive = {profile.Keepalive}"));
        var result = string.Join('\n', lines);
        WgConfigValidator.Validate(result);
        return result;
    }
}
