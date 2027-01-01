namespace AmneziaGeo.Decl;

public sealed record PersonalInvitation(
    Uri Endpoint,
    Guid Issuer,
    Guid Subscription,
    string SigningKey,
    string Token)
{
    public string? Protocol => Endpoint.Query switch
    {
        "?format=mixed&protocol=awg" => "awg",
        "?format=mixed&protocol=xray" => "xray",
        _ => null
    };

    public override string ToString() => Subscription.ToString("D");

    public static bool LooksLike(string url) => url.Contains("#ag2", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Отделяет параметры приглашения от адреса издателя.
    /// </summary>
    public static PersonalInvitation Parse(string url)
    {
        var separator = url.IndexOf('#');
        if (separator <= 0 || url.Length > 1024)
        {
            throw Invalid();
        }

        var address = url[..separator];
        var fragment = url[(separator + 1)..];
        var parts = fragment.Split('.');
        if (parts is not ["ag2", var issuerText, var key, var token]
            || !Guid.TryParseExact(issuerText, "D", out var issuer) || issuer == Guid.Empty
            || issuer.ToString("D") != issuerText || !SubscriptionCodec.IsRevision(token, 64)
            || ReadEndpoint(address) is not { } endpoint || !XraySignedMessage.ValidKey(key))
        {
            throw Invalid();
        }

        var pieces = endpoint.AbsolutePath.Split('/');
        if (pieces is not [.., "personal", var identifier]
            || !Guid.TryParseExact(identifier, "D", out var subscription) || subscription == Guid.Empty
            || subscription.ToString("D") != identifier)
        {
            throw Invalid();
        }

        return new PersonalInvitation(endpoint, issuer, subscription, key, token);
    }

    internal static Uri? ReadEndpoint(string url)
    {
        if (url is not { Length: > 0 and <= 560 }
            || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '@' or '#' or '%')
            || !Uri.TryCreate(url, UriKind.Absolute, out var endpoint) || endpoint.Port == 0
            || endpoint.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6)
            || endpoint.Query is not ("?format=mixed" or "?format=mixed&protocol=awg" or "?format=mixed&protocol=xray")
            || endpoint.AbsolutePath.StartsWith("//", StringComparison.Ordinal)
            || endpoint.AbsolutePath.Contains("..", StringComparison.Ordinal)
            || !endpoint.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.'))
        {
            return null;
        }

        var path = url.IndexOf('/', "https://".Length);
        return path > 0 && url[path..] == endpoint.PathAndQuery ? endpoint : null;
    }

    private static InvalidOperationException Invalid() => new("configuration-update-invalid");
}
