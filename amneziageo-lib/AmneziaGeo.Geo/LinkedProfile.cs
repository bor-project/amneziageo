using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal sealed record SignedProfileData(Guid SenderId, string Payload, string Signature);
internal sealed record LinkedAccess(Guid Server, string Role, string Address, string Baseline, SignedProfileData Pass);
internal sealed record LinkedAccessList(long Revision, LinkedAccess[] Entries);
internal sealed record ProfilePass(string Purpose, Guid Issuer, Guid Recipient, string Link, string Role, string Grant,
    string Subscription, long Member, long Vpn, string ClientKey, string ServerKey, long Expires, string Address);
internal sealed record ProfileStamp(string Purpose, Guid Issuer, string Subscription, long Member, long Vpn,
    long Revision, string Role, string Digest, string Binding);
internal sealed record LinkedProfile(long MemberId, string ClientPublicKey, string ServerPublicKey, string Host, int Port,
    string[] Addresses, string[] AllowedIps, string[] Dns, int Mtu, int Keepalive,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SignedProfileData? Proof = null);

internal static class LinkedProfileReader
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
    };

    internal static bool IsPublic(string body)
    {
        if (!body.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            return root.TryGetProperty("view", out var view) && view.ValueKind == JsonValueKind.String && view.GetString() == "public"
                || root.TryGetProperty("proof", out _) && root.TryGetProperty("clientPublicKey", out _);
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
    }

    internal static T? Verify<T>(SignedProfileData proof, LinkedNodes nodes) where T : class
    {
        if (proof.SenderId != nodes.Issuer || proof.Payload is not { Length: > 0 and <= 2800 }
            || proof.Signature.Length != 86)
        {
            return null;
        }

        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Base64Url.DecodeFromChars(nodes.SigningKey), out _);
        var bytes = Base64Url.DecodeFromChars(proof.Payload);
        return verifier.VerifyData(bytes, Base64Url.DecodeFromChars(proof.Signature), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation) ? JsonSerializer.Deserialize<T>(bytes, Json) : null;
    }

    internal static Uri? Target(LinkedNodes nodes, LinkedAccess access, DateTimeOffset now)
    {
        var node = nodes.Nodes.FirstOrDefault(one => one.Server == access.Server && one.Role == access.Role && one.Id == "profile");
        if (node is null || node.Expires <= now.UtcTicks || access.Baseline.Length != 64
            || !Uri.TryCreate(access.Address, UriKind.Absolute, out var address) || address.Scheme != "https"
            || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0
            || !address.AbsolutePath.EndsWith("/api/federation/public/member", StringComparison.Ordinal)
            || address.IdnHost != node.Host || address.Port != node.Port
            || Verify<ProfilePass>(access.Pass, nodes) is not { Purpose: "profile-read-v1" } pass
            || pass.Address != access.Address || pass.Recipient != access.Server || pass.Role != access.Role
            || pass.Issuer != nodes.Issuer || pass.Subscription != nodes.Subscription || pass.Member != nodes.Member
            || pass.Vpn != nodes.Vpn || pass.ServerKey != nodes.ServerKey || pass.ClientKey != nodes.ClientKey
            || pass.Expires != node.Expires)
        {
            return null;
        }

        return address;
    }

    internal static (long Revision, string Digest, string Text)? Merge(
        LinkedNodes nodes,
        LinkedAccess access,
        string text,
        byte[] response,
        DateTimeOffset now,
        long minimum,
        bool allowTransfer = false)
    {
        if (ConfigServices.Target(text) is not { } target || target.ServerKey != nodes.ServerKey
            || !Curve25519.IsKey(target.PrivateKey) || Curve25519.PublicOf(target.PrivateKey) != nodes.ClientKey
            || JsonSerializer.Deserialize<LinkedProfile>(response, Json) is not { Proof: { } proof } profile
            || profile.ClientPublicKey != nodes.ClientKey || !Curve25519.IsKey(profile.ServerPublicKey)
            || profile.ServerPublicKey != nodes.ServerKey && !allowTransfer
            || profile.MemberId != nodes.Member || Verify<ProfileStamp>(proof, nodes) is not { } stamp
            || stamp.Purpose != "profile-v1" && !(allowTransfer && stamp.Purpose == "profile-v2")
            || stamp.Issuer != nodes.Issuer || stamp.Subscription != nodes.Subscription || stamp.Role != access.Role
            || stamp.Member != nodes.Member || stamp.Vpn <= 0 || stamp.Revision < minimum
            || (stamp.Vpn != nodes.Vpn || profile.ServerPublicKey != nodes.ServerKey)
                && (!allowTransfer || stamp.Purpose != "profile-v2" || access.Role != "subscriptions"
                    || stamp.Revision <= nodes.Revision)
            || stamp.Revision > now.UtcTicks + 3 * TimeSpan.TicksPerMinute || stamp.Revision < now.UtcTicks - TimeSpan.TicksPerDay
            || stamp.Revision < nodes.Revision && stamp.Digest != access.Baseline
            || stamp.Digest != Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile with { Proof = null }, Json)))
            || !Valid(profile))
        {
            return null;
        }

        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sections = lines.Select(line => line.Split('#')[0].Trim()).Where(line => line.StartsWith('['));
        if (!sections.SequenceEqual(["[Interface]", "[Peer]"], StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var keys = lines.Select(line => line.Split('#')[0].Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(item => item.Length == 2).ToLookup(item => item[0], item => item[1], StringComparer.OrdinalIgnoreCase);
        var psk = keys["PresharedKey"].FirstOrDefault() ?? "";
        if (keys["PrivateKey"].Count() != 1 || keys["PublicKey"].Count() != 1 || keys["PresharedKey"].Count() > 1
            || psk.Length > 0 && !Curve25519.IsKey(psk) || stamp.Binding.Length != 64)
        {
            return null;
        }

        var privateKey = Curve25519.Bytes(target.PrivateKey);
        var remote = Curve25519.Bytes(profile.ServerPublicKey);
        var shared = Curve25519.Product(privateKey, remote);
        CryptographicOperations.ZeroMemory(privateKey);
        if (shared.All(value => value == 0))
        {
            return null;
        }

        var input = stamp.Purpose == "profile-v2" ? TransportBinding(keys, psk) : "profile-keys-v1:" + psk;
        var context = Encoding.UTF8.GetBytes(input);
        var binding = HMACSHA256.HashData(shared, context);
        CryptographicOperations.ZeroMemory(shared);
        if (!CryptographicOperations.FixedTimeEquals(binding, Convert.FromHexString(stamp.Binding)))
        {
            return null;
        }

        var endpoint = profile.Host.Contains(':') ? $"[{profile.Host}]" : profile.Host;
        var updated = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Address"] = string.Join(", ", profile.Addresses),
            ["DNS"] = string.Join(", ", profile.Dns),
            ["MTU"] = profile.Mtu == 0 ? "" : profile.Mtu.ToString(CultureInfo.InvariantCulture),
            ["Endpoint"] = string.Create(CultureInfo.InvariantCulture, $"{endpoint}:{profile.Port}"),
            ["AllowedIPs"] = string.Join(", ", profile.AllowedIps),
            ["PersistentKeepalive"] = profile.Keepalive.ToString(CultureInfo.InvariantCulture),
        };
        if (profile.ServerPublicKey != nodes.ServerKey)
        {
            updated["PublicKey"] = profile.ServerPublicKey;
        }

        var result = new List<string>();
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Split('#')[0].Trim();
            if (line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase))
            {
                Write("Address");
                Write("DNS");
                Write("MTU");
            }

            var key = line.Split('=', 2)[0].Trim();
            if (line.Contains('=') && updated.ContainsKey(key))
            {
                Write(key);
            }
            else
            {
                result.Add(raw);
            }
        }

        Write("Endpoint");
        Write("AllowedIPs");
        Write("PersistentKeepalive");
        var merged = string.Join(text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n", result);
        WgConfigValidator.Validate(merged);
        return (stamp.Revision, stamp.Digest, merged);

        void Write(string key)
        {
            if (replaced.Add(key) && updated[key].Length > 0)
            {
                result.Add($"{key} = {updated[key]}");
            }
        }
    }

    private static string TransportBinding(ILookup<string, string> keys, string psk)
    {
        var fields = keys.SelectMany(group => group.Select(value => (Key: group.Key.ToLowerInvariant(), Value: value.Trim())))
            .Where(item => item.Key is "jc" or "jmin" or "jmax" or "s1" or "s2" or "s3" or "s4"
                or "h1" or "h2" or "h3" or "h4" or "i1" or "i2" or "i3" or "i4" or "i5"
                or "headerprotectionkey" or "contentpaddingaddition" or "rekeyaftertime" or "rekeytimeout"
                or "rejectaftertime" or "keepalivetimeout" or "maxhandshakeattempts" or "randomtrailers" or "disablecookies")
            .Select(item => $"{item.Key}={item.Value}")
            .Order(StringComparer.Ordinal);
        return "profile-keys-v2:" + psk + "\n" + string.Join("\n", fields);
    }

    internal static bool Valid(LinkedProfile profile) =>
        profile.Host is { Length: > 0 and <= 253 } && !profile.Host.Any(value => value is '%' or '[' or ']' || char.IsWhiteSpace(value))
        && Uri.CheckHostName(profile.Host) != UriHostNameType.Unknown
        && profile.Port is > 0 and <= 65535 && profile.Mtu is >= 0 and <= 65535 && profile.Keepalive is >= 0 and <= 65535
        && profile.Addresses is { Length: > 0 and <= 64 } && profile.Addresses.All(Network)
        && profile.AllowedIps is { Length: <= 8192 } && profile.AllowedIps.All(Network)
        && profile.Dns is { Length: <= 64 } && profile.Dns.All(item => Address(item, out _));

    private static bool Network(string? value) => value is { Length: > 0 and <= 64 }
        && value.Split('/') is [var host, var prefix] && Address(host, out var bits)
        && int.TryParse(prefix, NumberStyles.None, CultureInfo.InvariantCulture, out var length) && length <= bits;

    private static bool Address(string? host, out int bits)
    {
        bits = 0;
        if (host is null || host.Contains('%') || !IPAddress.TryParse(host, out var address) || host != address.ToString())
        {
            return false;
        }

        bits = address.GetAddressBytes().Length * 8;
        return true;
    }
}
