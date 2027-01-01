using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal sealed record PersonalIndexResponse(byte[]? Envelope, string Etag);

/// <summary>
/// Запрашивает персональную подписку у издателя и подтверждённых зеркал.
/// </summary>
internal sealed class PersonalTransport
{
    private readonly GeoHttp _http;
    private readonly IStateStore _store;
    private readonly PersonalInvitation _invitation;
    private readonly string _installation;
    private readonly HashSet<string> _endpoints = new(StringComparer.Ordinal);

    /// <summary>
    /// ctor
    /// </summary>
    internal PersonalTransport(
        GeoHttp http,
        IStateStore store,
        PersonalInvitation invitation,
        string installation,
        IReadOnlyList<string>? mirrors = null)
    {
        if (!SubscriptionCodec.IsRevision(installation, 64) || !SubscriptionCodec.IsRevision(invitation.Token, 64)
            || installation == invitation.Token)
        {
            throw InvalidResponse();
        }

        _http = http;
        _store = store;
        _invitation = invitation;
        _installation = installation;
        _endpoints.Add(invitation.Endpoint.AbsoluteUri);
        foreach (var address in mirrors ?? [])
        {
            if (!PersonalCodec.ValidMirror(invitation, address))
            {
                throw InvalidResponse();
            }

            var mirror = new Uri(address);
            _endpoints.Add(mirror.AbsoluteUri);
        }
    }

    internal async Task<PersonalIndexResponse> IndexAsync(
        Uri endpoint,
        string etag,
        bool enroll,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        if (enroll)
        {
            if (endpoint != _invitation.Endpoint || etag.Length != 0)
            {
                throw InvalidResponse();
            }

            var device = DeviceName();
            request.Headers.Add("X-AmneziaGeo-Device-Name", device);
        }
        else if (etag.Length > 0)
        {
            var condition = Condition(etag);
            request.Headers.IfNoneMatch.Add(condition);
        }

        return await SendAsync(request, etag, null, ct).ConfigureAwait(false);
    }

    internal async Task<byte[]> FileAsync(
        Uri endpoint,
        PersonalItem item,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        if (item.State != "ready" || item.Revision is null || item.Url is null || !PersonalCodec.ValidFile(_invitation, item))
        {
            throw InvalidResponse();
        }

        var address = endpoint.GetLeftPart(UriPartial.Authority) + item.Url;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        var result = await SendAsync(request, string.Empty, item.Revision, ct).ConfigureAwait(false);
        return result.Envelope ?? throw InvalidResponse();
    }

    internal async Task<byte[]> RoutesAsync(
        Uri endpoint,
        PersonalItem item,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        if (!PersonalCodec.ValidFile(_invitation, item)
            || item.Routes is not { Compact: true } routes || !routes.Valid())
        {
            throw InvalidResponse();
        }

        var root = endpoint.GetLeftPart(UriPartial.Path);
        var generation = item.Generation.ToString(CultureInfo.InvariantCulture);
        var address = $"{root}/{item.Id:D}/{generation}/{routes.Revision}/routes{endpoint.Query}";
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        var response = await SendAsync(request, string.Empty, routes.Revision, ct, routes: true).ConfigureAwait(false);
        return response.Envelope ?? throw InvalidResponse();
    }

    internal async Task<byte[]> CatalogAsync(
        Uri endpoint,
        PersonalItem item,
        PersonalCatalogStamp stamp,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        if (!PersonalCodec.ValidFile(_invitation, item) || stamp.State != "ready" || !stamp.Valid())
        {
            throw InvalidResponse();
        }

        var root = endpoint.GetLeftPart(UriPartial.Path);
        var generation = item.Generation.ToString(CultureInfo.InvariantCulture);
        var address = $"{root}/{item.Id:D}/{generation}/{stamp.Revision}/catalog{endpoint.Query}";
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        var response = await SendAsync(request, string.Empty, stamp.Revision, ct).ConfigureAwait(false);
        return response.Envelope ?? throw InvalidResponse();
    }

    internal async Task<byte[]> UsageAsync(Uri endpoint, CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        var address = endpoint.GetLeftPart(UriPartial.Path) + "/usage" + endpoint.Query;
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        var response = await SendAsync(request, string.Empty, null, ct, usage: true).ConfigureAwait(false);
        return response.Envelope ?? throw InvalidResponse();
    }

    internal async Task ConfirmAsync(
        Uri endpoint,
        string etag,
        long version,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        if (version < 1)
        {
            throw InvalidResponse();
        }

        var address = endpoint.GetLeftPart(UriPartial.Path) + "/applied" + endpoint.Query;
        using var request = new HttpRequestMessage(HttpMethod.Post, address);
        var condition = Condition(etag);
        request.Headers.IfMatch.Add(condition);
        var number = version.ToString(CultureInfo.InvariantCulture);
        request.Headers.Add("X-AmneziaGeo-Version", number);
        await SendAsync(request, string.Empty, null, ct).ConfigureAwait(false);
    }

    internal async Task<bool> WaitAsync(
        Uri endpoint,
        string etag,
        CancellationToken ct)
    {
        CheckEndpoint(endpoint);
        using var request = new HttpRequestMessage(HttpMethod.Head, endpoint);
        var condition = Condition(etag);
        request.Headers.IfNoneMatch.Add(condition);
        var result = await SendAsync(request, etag, null, ct).ConfigureAwait(false);
        return result.Etag != etag;
    }

    private void CheckEndpoint(Uri endpoint)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != Uri.UriSchemeHttps
            || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0
            || !_endpoints.Contains(endpoint.AbsoluteUri))
        {
            throw InvalidResponse();
        }
    }

    private static EntityTagHeaderValue Condition(string etag)
    {
        if (!SubscriptionCodec.IsRevision(etag, 32))
        {
            throw InvalidResponse();
        }

        var quoted = $"\"{etag}\"";
        return new EntityTagHeaderValue(quoted);
    }

    private static string DeviceName()
    {
        var label = Environment.MachineName.Trim();
        if (label.Length is 0 or > 128 || label.Any(char.IsControl))
        {
            label = OperatingSystem.IsAndroid() ? "Android" : OperatingSystem.IsWindows() ? "Windows" : "Linux";
        }

        var bytes = Encoding.UTF8.GetBytes(label);
        return Base64Url.EncodeToString(bytes);
    }

    private async Task<PersonalIndexResponse> SendAsync(
        HttpRequestMessage request,
        string known,
        string? revision,
        CancellationToken ct,
        bool usage = false,
        bool routes = false)
    {
        var hwid = await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _invitation.Token);
        request.Headers.Add("X-AmneziaGeo-Client", "1");
        request.Headers.Add("X-Hwid", hwid);
        request.Headers.Add("X-AmneziaGeo-Installation", _installation);

        try
        {
            var source = (_invitation.Issuer, _invitation.Subscription);
            using var response = await _http.ReadSubscriptionAsync(
                request, string.Empty, ct, HttpCompletionOption.ResponseHeadersRead, source).ConfigureAwait(false);
            if (request.Method == HttpMethod.Post && response.StatusCode == HttpStatusCode.NoContent)
            {
                return new PersonalIndexResponse(null, string.Empty);
            }

            if (usage && response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized or HttpStatusCode.Gone)
            {
                throw new InvalidOperationException("personal-usage-denied");
            }

            if (request.Method == HttpMethod.Post || response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.NotModified))
            {
                var index = revision is null && !usage && request.Method != HttpMethod.Post;
                throw StatusError(response.StatusCode, index);
            }

            var size = revision is null ? 32 : 64;
            var tag = usage ? string.Empty : ReadTag(response, size);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return tag == known ? new PersonalIndexResponse(null, tag) : throw InvalidResponse();
            }

            if (request.Method == HttpMethod.Head)
            {
                return new PersonalIndexResponse(null, tag);
            }

            var limit = usage ? PersonalUsage.Limit : routes ? OfferedRoutes.Limit : PersonalCodec.MaxFeedBytes;
            if (response.Content.Headers.ContentRange is not null
                || response.Content.Headers.ContentLength > limit
                || revision is not null && revision != tag)
            {
                throw InvalidResponse();
            }

            await response.Content.LoadIntoBufferAsync(limit, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (body.Length == 0 || body.Length > limit
                || !routes && revision is not null && SubscriptionCodec.Digest(body) != revision)
            {
                throw InvalidResponse();
            }

            return new PersonalIndexResponse(body, tag);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            _http.ReportPersonalFailure(ex);
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException(SubscriptionEntry.ConnectionInterrupted);
        }
    }

    private static string ReadTag(HttpResponseMessage response, int size)
    {
        if (!response.Headers.TryGetValues("ETag", out var values) || values.Count() != 1
            || response.Headers.ETag is not { IsWeak: false } tag)
        {
            throw InvalidResponse();
        }

        var revision = tag.Tag.Trim('"');
        return SubscriptionCodec.IsRevision(revision, size) ? revision : throw InvalidResponse();
    }

    private static InvalidOperationException StatusError(HttpStatusCode status, bool index) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict or HttpStatusCode.Gone when index => new(SubscriptionEntry.PersonalUnavailable),
        HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout when index => new(SubscriptionEntry.PersonalRetryLater),
        _ when index && (int)status is >= 500 and < 600 => new(SubscriptionEntry.PersonalRetryLater),
        HttpStatusCode.PreconditionFailed => new("configuration-update-stale"),
        HttpStatusCode.NotFound => new("personal-http-404"),
        HttpStatusCode.Conflict => new("personal-http-409"),
        HttpStatusCode.TooManyRequests => new("personal-http-429"),
        HttpStatusCode.ServiceUnavailable => new("personal-http-503"),
        _ => InvalidResponse(),
    };

    private static InvalidOperationException InvalidResponse() => new("configuration-update-invalid");
}
