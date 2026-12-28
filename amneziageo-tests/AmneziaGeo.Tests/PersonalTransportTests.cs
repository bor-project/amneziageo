using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private static readonly string PersonalTransportKey = new('c', 64);
    private static readonly string PersonalTransportTag = new('d', 32);
    private const string PersonalPath = "/custom/personal/d0ed8382-be94-475c-a1cc-0704bc5ece09";
    private const string PersonalAddress = PersonalPath + "?format=mixed";
    private const string PersonalMirror = "https://mirror.example:9443" + PersonalAddress;

    [Fact]
    public async Task PersonalTransportSendsOneIdentityAndNamesOnlyTheInitialRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        var hwid = await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
        var expectedBearer = "Bearer " + invitation.Token;
        var expectedEtag = $"\"{PersonalTransportTag}\"";
        var envelope = "signed index"u8.ToArray();
        var file = "one\ntwo"u8.ToArray();
        var item = TransportItem(file);
        var mirror = new Uri(PersonalMirror);
        var next = new string('e', 32);
        var step = 0;
        using var panel = new PersonalHttpHandler(Reply);
        using var http = SubscriptionHttp.For(panel);
        var mirrors = new[] { PersonalMirror };
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey, mirrors);

        var first = await transport.IndexAsync(invitation.Endpoint, string.Empty, true, ct).ConfigureAwait(false);
        Assert.Equal(PersonalTransportTag, first.Etag);
        Assert.Equal(envelope, first.Envelope);
        var same = await transport.IndexAsync(mirror, first.Etag, false, ct).ConfigureAwait(false);
        Assert.Null(same.Envelope);
        Assert.Equal(first.Etag, same.Etag);
        var bytes = await transport.FileAsync(mirror, item, ct).ConfigureAwait(false);
        Assert.Equal(file, bytes);
        await transport.ConfirmAsync(mirror, first.Etag, 7, ct).ConfigureAwait(false);
        var unchanged = await transport.WaitAsync(mirror, first.Etag, ct).ConfigureAwait(false);
        var changed = await transport.WaitAsync(mirror, first.Etag, ct).ConfigureAwait(false);
        Assert.False(unchanged);
        Assert.True(changed);
        Assert.Equal(6, step);

        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            var url = request.RequestUri!;
            var headers = request.Headers;
            var bearer = TransportHeader(request, "Authorization");
            var device = TransportHeader(request, "X-Hwid");
            var installation = TransportHeader(request, "X-AmneziaGeo-Installation");
            Assert.Equal(expectedBearer, bearer);
            Assert.Equal(hwid, device);
            Assert.Equal(PersonalTransportKey, installation);
            Assert.Empty(url.Fragment);
            Assert.Null(request.Content);
            step++;
            if (step == 1)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(invitation.Endpoint, url);
                Assert.Empty(headers.IfNoneMatch);
                var encoded = TransportHeader(request, "X-AmneziaGeo-Device-Name");
                var nameBytes = Base64Url.DecodeFromChars(encoded);
                var name = Encoding.UTF8.GetString(nameBytes);
                Assert.InRange(name.Length, 1, 128);
                return TransportReply(HttpStatusCode.OK, PersonalTransportTag, envelope);
            }

            var named = headers.Contains("X-AmneziaGeo-Device-Name");
            Assert.False(named);
            Assert.Equal(mirror.Authority, url.Authority);
            if (step == 3)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(item.Url, url.PathAndQuery);
                Assert.Empty(headers.IfNoneMatch);
                return TransportReply(HttpStatusCode.OK, item.Revision!, file);
            }

            if (step == 4)
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                const string appliedPath = PersonalPath + "/applied?format=mixed";
                Assert.Equal(appliedPath, url.PathAndQuery);
                var applied = TransportHeader(request, "If-Match");
                var version = TransportHeader(request, "X-AmneziaGeo-Version");
                Assert.Equal(expectedEtag, applied);
                Assert.Equal("7", version);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            var expected = step == 2 ? HttpMethod.Get : HttpMethod.Head;
            Assert.Equal(expected, request.Method);
            Assert.Equal(mirror, url);
            var match = TransportHeader(request, "If-None-Match");
            Assert.Equal(expectedEtag, match);
            return step == 6 ? TransportReply(HttpStatusCode.OK, next)
                : TransportReply(HttpStatusCode.NotModified, PersonalTransportTag);
        }
    }

    [Fact]
    public async Task PersonalTransportChecksTheTargetBeforeReadingTheIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        var mirror = new Uri(PersonalMirror);
        var data = "example"u8.ToArray();
        var original = TransportItem(data);
        var wrong = original with { Url = "//other.example/download" };
        using var panel = new PersonalHttpHandler(_ => throw new Xunit.Sdk.XunitException("Unexpected HTTP request"));
        using var http = SubscriptionHttp.For(panel);
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(mirror, string.Empty, false, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.FileAsync(invitation.Endpoint, wrong, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.ConfirmAsync(mirror, PersonalTransportTag, 7, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.WaitAsync(mirror, PersonalTransportTag, ct)).ConfigureAwait(false);
        var mirrors = new[] { PersonalMirror };
        var trusted = new PersonalTransport(http, _store, invitation, PersonalTransportKey, mirrors);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => trusted.IndexAsync(mirror, string.Empty, true, ct)).ConfigureAwait(false);
        var hwid = await _store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
        Assert.Null(hwid);
    }

    [Theory]
    [InlineData(HttpStatusCode.Redirect, "configuration-update-invalid")]
    [InlineData(HttpStatusCode.NotFound, "personal-http-404")]
    [InlineData(HttpStatusCode.Conflict, "personal-http-409")]
    [InlineData(HttpStatusCode.PreconditionFailed, "configuration-update-stale")]
    [InlineData(HttpStatusCode.TooManyRequests, "personal-http-429")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "personal-http-503")]
    public async Task PersonalTransportDistinguishesFailedConfirmations(HttpStatusCode status, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        using var panel = new PersonalHttpHandler(_ => new HttpResponseMessage(status));
        using var http = SubscriptionHttp.For(panel);
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.ConfirmAsync(invitation.Endpoint, PersonalTransportTag, 7, ct)).ConfigureAwait(false);
        Assert.Equal(reason, error.Message);
    }

    [Theory]
    [InlineData("body")]
    [InlineData("tag")]
    [InlineData("weak")]
    [InlineData("duplicate")]
    [InlineData("range")]
    [InlineData("length")]
    [InlineData("304")]
    public async Task PersonalTransportRequiresTheExactCompleteFile(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        var data = "link"u8.ToArray();
        var item = TransportItem(data);
        var body = fault == "body" ? "another link"u8.ToArray() : data;
        var tag = fault == "tag" ? new string('b', 64) : item.Revision!;
        using var panel = new PersonalHttpHandler(Reply);
        using var http = SubscriptionHttp.For(panel);
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.FileAsync(invitation.Endpoint, item, ct)).ConfigureAwait(false);
        Assert.Equal("configuration-update-invalid", error.Message);

        HttpResponseMessage Reply(HttpRequestMessage request)
        {
            var code = fault == "304" ? HttpStatusCode.NotModified : HttpStatusCode.OK;
            var response = TransportReply(code, tag, body);
            if (fault == "weak")
            {
                var quoted = $"\"{tag}\"";
                response.Headers.ETag = new EntityTagHeaderValue(quoted, true);
            }
            else if (fault == "duplicate")
            {
                response.Headers.TryAddWithoutValidation("ETag", "\"unexpected\"");
            }
            else if (fault == "range")
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 3, 10);
            }
            else if (fault == "length")
            {
                response.Content.Headers.ContentLength = PersonalCodec.MaxFeedBytes + 1;
            }

            return response;
        }
    }

    [Fact]
    public async Task PersonalTransportHidesNetworkFailureDetailsAndHonorsCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        using var panel = new PersonalHttpHandler(_ => throw new HttpRequestException(invitation.Token));
        using var http = SubscriptionHttp.For(panel);
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(invitation.Endpoint, string.Empty, true, ct)).ConfigureAwait(false);
        Assert.Equal(SubscriptionEntry.ConnectionInterrupted, error.Message);
        var details = error.ToString();
        Assert.DoesNotContain(invitation.Token, details, StringComparison.Ordinal);

        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transport.WaitAsync(invitation.Endpoint, PersonalTransportTag, stopped.Token)).ConfigureAwait(false);
    }

    [Fact]
    public async Task PersonalTransportRejectsWrongCertificateBeforeSendingHeaders()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new TlsPanel(name: "wrong.example");
        using var client = new HttpClient();
        var logger = NullLogger<GeoHttp>.Instance;
        var roots = new X509Certificate2Collection { panel.Root };
        using var http = new GeoHttp(client, logger, roots: roots);
        var address = panel.Url(PersonalAddress);
        var endpoint = new Uri(address);
        var invitation = TransportInvitation() with { Endpoint = endpoint };
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(endpoint, string.Empty, true, ct)).ConfigureAwait(false);
        Assert.Equal(0, panel.Served);
    }

    [Fact]
    public async Task PersonalTransportNeverFollowsRedirectsEvenToAnotherTrustedHost()
    {
        var ct = TestContext.Current.CancellationToken;
        using var target = new TlsPanel();
        var destination = target.Url(PersonalAddress);
        var redirect = new Uri(destination);
        using var panel = new TlsPanel(status: 307) { Redirect = redirect };
        using var client = new HttpClient();
        var logger = NullLogger<GeoHttp>.Instance;
        var roots = new X509Certificate2Collection { panel.Root, target.Root };
        using var http = new GeoHttp(client, logger, roots: roots);
        var address = panel.Url(PersonalAddress);
        var endpoint = new Uri(address);
        var invitation = TransportInvitation() with { Endpoint = endpoint };
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(endpoint, string.Empty, true, ct)).ConfigureAwait(false);
        Assert.Equal("configuration-update-invalid", error.Message);
        Assert.Equal(1, panel.Served);
        Assert.Equal(0, target.Served);
    }

    [Fact]
    public async Task PersonalTransportRequiresTheRequestedEtagOnNotModified()
    {
        var ct = TestContext.Current.CancellationToken;
        var invitation = TransportInvitation();
        using var panel = new PersonalHttpHandler(_ => TransportReply(HttpStatusCode.NotModified, PersonalTransportTag));
        using var http = SubscriptionHttp.For(panel);
        var transport = new PersonalTransport(http, _store, invitation, PersonalTransportKey);
        var other = new string('b', 32);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(invitation.Endpoint, other, false, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.IndexAsync(invitation.Endpoint, string.Empty, true, ct)).ConfigureAwait(false);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.WaitAsync(invitation.Endpoint, other, ct)).ConfigureAwait(false);
    }

    private static PersonalInvitation TransportInvitation()
    {
        const string url = "https://publisher.example" + PersonalAddress;
        var endpoint = new Uri(url);
        var id = Guid.Parse("d0ed8382-be94-475c-a1cc-0704bc5ece09");
        var issuer = Guid.NewGuid();
        var token = new string('a', 64);
        return new PersonalInvitation(endpoint, issuer, id, "test", token);
    }

    private static PersonalItem TransportItem(byte[] data)
    {
        var id = Guid.NewGuid();
        var server = Guid.NewGuid();
        var tag = SubscriptionCodec.Digest(data);
        var url = $"{PersonalPath}/{id:D}/1/{tag}?format=mixed";
        return new PersonalItem(id, server, "xray", 1, 0, 0, "ready", "name", tag, url);
    }

    private static string TransportHeader(HttpRequestMessage request, string header)
    {
        var values = request.Headers.GetValues(header);
        return Assert.Single(values);
    }

    private static HttpResponseMessage TransportReply(
        HttpStatusCode code,
        string tag,
        byte[]? body = null)
    {
        var response = new HttpResponseMessage(code);
        var quoted = $"\"{tag}\"";
        response.Headers.ETag = new EntityTagHeaderValue(quoted);
        if (body is not null)
        {
            response.Content = new ByteArrayContent(body);
        }

        return response;
    }

    private sealed class PersonalHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _reply;

        /// <summary>
        /// ctor
        /// </summary>
        internal PersonalHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> reply)
        {
            _reply = reply;
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = _reply(request);
            return Task.FromResult(response);
        }
    }
}
#pragma warning restore xUnit1030
