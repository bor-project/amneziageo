using System.Buffers.Text;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

internal static class SignedHelloHttp
{
    private const int MaxBody = 1024 * 1024;
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient(
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = connect,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(8),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };
        GeoHttp.ConfigureSubscriptionTls(handler, string.Empty, CarriedRoots.Isrg);
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static string Nonce()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Base64Url.EncodeToString(bytes);
    }

    internal static async Task<(int Status, byte[] Body)> PostAsync(
        string address,
        JsonElement envelope,
        string nonce,
        string? hwid,
        CancellationToken ct,
        string? routes = null,
        bool connecting = false,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null,
        SubscriptionSyncRequest? subscription = null,
        PersonalHelloAccess? access = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
        {
            return (0, []);
        }

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            var name = hwid is null ? "pass" : "ticket";
            json.WritePropertyName(name);
            envelope.WriteTo(json);
            json.WriteString("nonce", nonce);
            if (hwid is not null && subscription is not null)
            {
                json.WritePropertyName(SubscriptionSyncOffer.Feature);
                JsonSerializer.Serialize(json, subscription, JsonSerializerOptions.Web);
            }
            json.WriteEndObject();
        }

        if (buffer.Length > 4096)
        {
            return (0, []);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, uri);
        var body = buffer.ToArray();
        request.Content = new ByteArrayContent(body);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        if (hwid is not null)
        {
            request.Headers.Add("X-Hwid", hwid);
            request.Headers.Add("X-AmneziaGeo-Client", "1");
            if (access is not null && access.Accepts(uri))
            {
                var authorization = new AuthenticationHeaderValue("Bearer", access.Token);
                request.Headers.Authorization = authorization;
                request.Headers.Add("X-AmneziaGeo-Installation", access.Installation);
            }
            if (connecting)
            {
                request.Headers.Add("X-AmneziaGeo-Connect", "1");
            }

            if (routes is not null)
            {
                request.Headers.Add(ProfilePolicy.Header, "v1");
                request.Headers.Add(OfferedRoutes.Header, routes);
            }
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = TimeSpan.FromSeconds(15);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        try
        {
            using var dedicated = connect is null ? null : CreateClient(connect);
            var client = dedicated ?? Client;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (code != 200)
            {
                return (code, []);
            }

            var limit = routes is null ? MaxBody : 2 * OfferedRoutes.Limit;
            await response.Content.LoadIntoBufferAsync(limit, token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            return (code, bytes);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or OperationCanceledException)
        {
            LogFailure(ex);
            return (0, []);
        }
    }

    private static void LogFailure(Exception error)
    {
        var type = error.GetType().Name;
        System.Diagnostics.Debug.WriteLine(type);
        System.Diagnostics.Debug.WriteLine(error.StackTrace);
    }
}
