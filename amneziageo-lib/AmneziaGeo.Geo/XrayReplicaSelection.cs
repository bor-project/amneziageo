using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Selects a permitted endpoint for the current Xray member.
/// </summary>
internal static class XrayReplicaSelection
{
    internal static (string Selected, string Variants)? Select(
        string current,
        string variants,
        XrayVerifiedReplica replica)
    {
        if (!XrayLinkCodec.TryRead(current, out var endpoint))
        {
            return null;
        }

        var links = replica.Links.Length > 0 ? replica.Links : Project(current, variants, replica.Addresses);
        if (links is not { Length: > 0 })
        {
            return null;
        }

        var fingerprint = XrayHelloVerifier.Fingerprint(current);
        var selected = links.FirstOrDefault(link => XrayHelloVerifier.Fingerprint(link) == fingerprint);
        selected ??= links.FirstOrDefault(link => XrayLinkCodec.TryRead(link, out var address)
            && address.IdnHost == endpoint.IdnHost && address.Port == endpoint.Port);
        var lines = string.Join('\n', links);
        return (selected ?? links[0], lines);
    }

    private static string[]? Project(
        string current,
        string variants,
        XrayMirrorAddress[] addresses)
    {
        var lines = variants.Length > 0 ? variants.Split('\n') : [current];
        if (lines.Length > 64 || addresses.Length is 0 or > 64)
        {
            return null;
        }

        var templates = new Dictionary<XrayMirrorAddress, string>();
        foreach (var line in lines)
        {
            if (!XrayLinkCodec.TryRead(line, out var address)
                || ProxyTargetRules.NormalizeHost(address.IdnHost) is not { } host)
            {
                return null;
            }

            var query = System.Web.HttpUtility.ParseQueryString(address.Query);
            var transport = query["type"] ?? "tcp";
            var security = query["security"] ?? "none";
            var key = new XrayMirrorAddress(host, address.Port, transport, security);
            var text = XrayHelloVerifier.UnsignedLink(line);
            if (!templates.TryAdd(key, text))
            {
                return null;
            }
        }

        var unmatched = templates.Where(pair => !addresses.Contains(pair.Key)).ToArray();
        var result = new List<string>();
        foreach (var address in addresses)
        {
            if (templates.TryGetValue(address, out var exact))
            {
                result.Add(exact);
                continue;
            }

            var candidates = unmatched.Where(pair => Compatible(pair.Key, address)).ToArray();
            if (candidates.Length == 0)
            {
                candidates = templates.Where(pair => Compatible(pair.Key, address)).ToArray();
            }

            if (candidates.Length != 1
                || !XrayLinkCodec.TryReplaceAddress(candidates[0].Value, address.Host, address.Port, out var updated))
            {
                return null;
            }

            result.Add(updated);
        }

        return [.. result];
    }

    private static bool Compatible(XrayMirrorAddress source, XrayMirrorAddress target) =>
        source.Transport == target.Transport && source.Security == target.Security;
}
