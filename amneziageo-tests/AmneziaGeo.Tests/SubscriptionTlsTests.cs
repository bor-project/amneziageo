using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData("other.example", -1, 10, "Agent_SubscriptionTlsName")]
    [InlineData("localhost", -1, 0, "Agent_SubscriptionTlsExpired")]
    [InlineData("localhost", 1, 10, "Agent_SubscriptionTlsFuture")]
    public async Task InvalidCertificatesBlockImportAndPinnedRefresh(
        string name,
        int begins,
        int ends,
        string key)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new TlsPanel(name, leafBegins: begins, leafEnds: ends);
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, roots: [panel.Root]);
        var service = new SubscriptionService(http, _store, _library);
        var url = panel.Url("/sub/private?token=hidden");
        var endpoint = $"localhost:{panel.Port}";
        var expected = IpcMessage.Key(key, endpoint);

        var added = await service.AddAsync([url, "Test"], ct).ConfigureAwait(false);
        Assert.False(added.Ack.Ok);
        Assert.Equal(expected, added.Ack.Message);
        var entries = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(entries);

        var subscription = Fresh() with { Url = url, Pin = panel.Pin };
        await _store.SaveSubscriptionAsync(subscription, ct).ConfigureAwait(false);
        var refreshed = await service.RefreshAsync([subscription.Name], ct).ConfigureAwait(false);
        Assert.False(refreshed.Ack.Ok);
        Assert.Equal(expected, refreshed.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(expected, saved.LastError);
        var item = new SubscriptionItemViewModel(_ => Task.CompletedTask) { LastError = saved.LastError };
        var localized = Loc.Instance.Get(key, endpoint);
        Assert.Equal(localized, item.ErrorText);
        Assert.Contains(endpoint, item.ErrorText);
        Assert.DoesNotContain("private", item.ErrorText);
        Assert.DoesNotContain("hidden", item.ErrorText);
        Assert.Equal(0, panel.Served);
        Assert.Empty(_library.Names);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValidEndpointWorksWithCarriedRootOrKnownFingerprint(bool pinned)
    {
        var ct = TestContext.Current.CancellationToken;
        var config = Config("phone");
        var body = Body(config);
        using var panel = new TlsPanel(body: body);
        using var client = new HttpClient();
        var roots = new X509Certificate2Collection();
        if (!pinned)
        {
            roots.Add(panel.Root);
        }

        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, roots: roots);
        var reader = new SubscriptionRefresher(http, _store, _library);
        var url = panel.Url("/sub/abc");
        var pin = pinned ? panel.Pin : string.Empty;
        var subscription = Fresh() with { Url = url, Pin = pin };

        var result = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, panel.Served);
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task UnavailableOriginReportsInvalidMirrorCertificate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var catalog = source.Catalog(2, "one");
        await RememberAsync(source, catalog, "one", ct).ConfigureAwait(false);
        using var mirror = new TlsPanel(name: "wrong.example");
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, async (context, token) =>
        {
            if (context.DnsEndPoint.Host == "example.net")
            {
                throw new SocketException((int)SocketError.ConnectionRefused);
            }

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, mirror.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }, [mirror.Root]);
        var reader = new SubscriptionRefresher(http, _store, _library);
        var subscription = Fresh();
        var result = await reader.CheckAsync(subscription, ct).ConfigureAwait(false);
        var saved = await Stored().ConfigureAwait(false);
        var expected = IpcMessage.Key("Agent_SubscriptionTlsName", "mirror.example.net:443");
        Assert.Equal(expected, result.Error);
        Assert.Equal(expected, saved.LastError);
        Assert.Equal(0, mirror.Served);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TlsFailureKeepsTheConfirmedUpdateAndLocalProfile(bool edited)
    {
        var ct = TestContext.Current.CancellationToken;
        var name = await PendingPhoneAsync().ConfigureAwait(false);
        var pending = await ConfigurationUpdates.ReadAsync(_store, name, ct).ConfigureAwait(false);
        Assert.NotNull(pending);
        var before = _library.Text(name);
        if (edited)
        {
            before += "\n# local edit";
            await _library.EditAsync(name, before, ct).ConfigureAwait(false);
        }

        using var panel = new TlsPanel(name: "wrong.example");
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, roots: [panel.Root]);
        var service = new SubscriptionService(http, _store, _library);
        var stored = await Stored().ConfigureAwait(false);
        var address = panel.Url("/sub/private");
        var subscription = stored with { Url = address };
        await _store.SaveSubscriptionAsync(subscription, ct).ConfigureAwait(false);
        var result = await service.ApplyAsync([name, pending.Revision, pending.BaseRevision], ct).ConfigureAwait(false);

        var endpoint = $"localhost:{panel.Port}";
        var expected = IpcMessage.Key("Agent_SubscriptionTlsName", endpoint);
        var saved = await Stored().ConfigureAwait(false);
        var current = _library.Text(name);
        var retained = await ConfigurationUpdates.ReadAsync(_store, name, ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        Assert.Equal(expected, result.Ack.Message);
        Assert.Equal(expected, saved.LastError);
        Assert.Equal(before, current);
        Assert.Equal(pending.Revision, retained?.Revision);
        Assert.Equal(0, panel.Served);
    }

    [Fact]
    public void WeakRsaKeyCannotBeAcceptedByTrustOrPin()
    {
        using var rsa = RSA.Create(1024);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = LocalCertificate(request);
        var exception = Assert.ThrowsAny<AuthenticationException>(() =>
            SubscriptionTls.Validate("localhost", certificate, null, SslPolicyErrors.None, true, []));
        Assert.Equal("Agent_SubscriptionTlsWeakKey", exception.Message);
    }

    [Theory]
    [InlineData("1.2.840.113549.1.1.4", true)]
    [InlineData("1.2.840.113549.1.1.5", true)]
    [InlineData("1.2.840.10045.4.1", true)]
    [InlineData("1.2.840.113549.1.1.11", false)]
    [InlineData("1.2.840.10045.4.3.2", false)]
    public void SignatureStrengthIsIndependentOfThePlatform(string algorithm, bool weak)
    {
        var result = SubscriptionTls.WeakSignature(algorithm, default);
        Assert.Equal(weak, result);
    }

    [Fact]
    public void PssSignatureUsesTheDeclaredDigest()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        using var certificate = LocalCertificate(request);
        var algorithm = certificate.SignatureAlgorithm.Value;
        var valid = SubscriptionTls.WeakSignature(algorithm, certificate.RawDataMemory);
        Assert.False(valid);
        var defaultDigest = Convert.FromHexString("30113000300D06092A864886F70D01010A3000");
        var weak = SubscriptionTls.WeakSignature(algorithm, defaultDigest);
        Assert.True(weak);
    }

    [Fact]
    public void ValidEcdsaIsAcceptedAndAnUnknownRootIsIdentified()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        using var certificate = LocalCertificate(request);
        var valid = SubscriptionTls.Validate("localhost", certificate, null, SslPolicyErrors.None, false, []);
        Assert.True(valid);

        using var chain = new X509Chain();
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        var trusted = chain.Build(certificate);
        Assert.False(trusted);
        var error = Assert.ThrowsAny<AuthenticationException>(() =>
            SubscriptionTls.Validate("localhost", certificate, chain, SslPolicyErrors.RemoteCertificateChainErrors, false, []));
        Assert.Equal("Agent_SubscriptionTlsUntrusted", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnclassifiedTlsFailureDoesNotAccuseTheCertificateOrRevealTheUrl(bool nested)
    {
        const string url = "https://user:secret@example.net/sub/private?token=hidden";
        var cause = nested ? new AuthenticationException(url) : null;
        var failure = new HttpRequestException(HttpRequestError.SecureConnectionError, url, cause);
        var error = SubscriptionTls.Message(failure, url);
        var expected = IpcMessage.Key("Agent_SubscriptionTlsHandshake", "example.net:443");
        Assert.Equal(expected, error);
    }

    private static X509Certificate2 LocalCertificate(CertificateRequest request)
    {
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        var extension = names.Build();
        request.CertificateExtensions.Add(extension);
        var now = DateTimeOffset.UtcNow;
        var begins = now.AddDays(-1);
        var ends = now.AddDays(1);
        return request.CreateSelfSigned(begins, ends);
    }

    private static void AssertTrustFailure(string error, string endpoint)
    {
        var parsed = IpcMessage.TryParse(error, out var key, out var args);
        Assert.True(parsed);
        Assert.True(key is "Agent_SubscriptionTlsIncomplete" or "Agent_SubscriptionTlsUntrusted", key);
        Assert.Equal([endpoint], args);
    }
}
