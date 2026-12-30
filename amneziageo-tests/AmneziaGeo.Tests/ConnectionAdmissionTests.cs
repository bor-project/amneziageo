using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task ConnectionAdmissionSendsIdOnlyAfterTrustedDeviceRequestAndKeepsOriginal()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Config("access") + "\nPresharedKey = old\n";
        await _store.SaveConfigAsync("access", text, ct).ConfigureAwait(false);
        var key = ClientKey("temporary");
        var first = AdmissionOffer("device-id-required", null);
        var accepted = AdmissionOffer(null, key);
        var calls = new List<ServiceTarget>();
        var offers = new ServerOffers(_store, ask: Ask);
        var result = await offers.AuthorizeConnectionAsync("access", text, ServerOffer.None, ct).ConfigureAwait(false);
        Assert.Equal(2, calls.Count);
        Assert.All(calls, point => Assert.True(point.Connecting));
        Assert.Null(calls[0].AdmissionDevice);
        var installed = await _store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
        Assert.NotEmpty(installed!);
        Assert.Equal(installed, calls[1].AdmissionDevice);
        var expected = $"PresharedKey = {key}";
        Assert.Contains(expected, result);
        Assert.DoesNotContain("PresharedKey = old", result);
        var resolved = WgConfigEditor.SetEndpoint(result, "192.0.2.1:51821");
        var prepared = WgConfigEditor.EnsurePersistentKeepalive(resolved, 25);
        var payload = WgQuickToUapi.Convert(prepared);
        var bytes = Convert.FromBase64String(key);
        var hex = Convert.ToHexStringLower(bytes);
        var expectedLine = $"preshared_key={hex}";
        Assert.Contains(expectedLine, payload);
        var original = await _store.GetConfigTextAsync("access", ct).ConfigureAwait(false);
        Assert.Equal(text, original);
        var cache = await offers.OfferAsync("access", text, ct).ConfigureAwait(false);
        Assert.Empty(cache.Features);
        _ = await offers.AskAsync("access", text, ct).ConfigureAwait(false);
        Assert.False(calls[^1].Connecting);
        Assert.Null(calls[^1].AdmissionDevice);
        var background = await offers.OfferAsync("access", text, ct).ConfigureAwait(false);
        Assert.Empty(background.Features);

        Task<HelloReply> Ask(ServiceTarget point, CancellationToken _)
        {
            calls.Add(point);
            var offer = calls.Count == 1 ? first : accepted;
            var reply = new HelloReply(offer, true);
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public async Task AdmissionRechecksRestoredSessionWithoutSavingRuntimeKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = Config("session");
        var key = ClientKey("temporary");
        var first = AdmissionOffer("device-id-required", null);
        var accepted = AdmissionOffer(null, key);
        var denied = AdmissionOffer("device-mismatch", null);
        var responses = new Queue<ServerOffer>([first, accepted, first, denied]);
        var offers = new ServerOffers(_store, ask: Ask);
        var authorized = await offers.AuthorizeConnectionAsync("session", source, ServerOffer.None, ct, Read)
            .ConfigureAwait(false);
        var expected = $"PresharedKey = {key}";
        Assert.Contains(expected, authorized);
        var failure = await Assert.ThrowsAsync<AdmissionException>(() =>
            offers.AuthorizeConnectionAsync("session", source, ServerOffer.None, ct, Read)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.DeviceMismatch, failure.Reason);
        Assert.Empty(responses);
        Assert.DoesNotContain(key, source);
        var saved = await _store.GetConfigTextAsync("session", ct).ConfigureAwait(false);
        Assert.Null(saved);

        string? Read(string name) => name == "session" ? source : null;

        Task<HelloReply> Ask(ServiceTarget point, CancellationToken _)
        {
            var next = responses.Dequeue();
            var reply = new HelloReply(next, true);
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public async Task AdmissionLimitsUnknownAwgDiscoveryWithoutSwallowingCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Config("other");
        var offers = new ServerOffers(_store, ask: Ask);
        var deadline = TimeSpan.FromSeconds(2);
        var result = await offers.AuthorizeConnectionAsync("other", text, ServerOffer.None, ct)
            .WaitAsync(deadline, ct).ConfigureAwait(false);
        Assert.Equal(text, result);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            offers.AuthorizeConnectionAsync("other", text, ServerOffer.None, canceled.Token)).ConfigureAwait(false);

        static async Task<HelloReply> Ask(ServiceTarget point, CancellationToken token)
        {
            Assert.Null(point.AdmissionDevice);
            await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task AdmissionDeniesCorruptIdentityBeforeRegistration()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Config("access");
        await _store.SaveConfigAsync("access", text, ct).ConfigureAwait(false);
        await _store.SetSettingAsync(XrayOrigin.InstallationKey, "invalid", ct).ConfigureAwait(false);
        var first = AdmissionOffer("device-id-required", null);
        var response = new HelloReply(first, true);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(response));
        var failure = await Assert.ThrowsAsync<AdmissionException>(() =>
            offers.AuthorizeConnectionAsync("access", text, ServerOffer.None, ct)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.DeviceIdRequired, failure.Reason);
    }

    [Fact]
    public async Task StaleConfigurationCannotReleaseDeviceId()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Config("access");
        var moved = Config("another");
        await _store.SaveConfigAsync("access", text, ct).ConfigureAwait(false);
        var first = AdmissionOffer("device-id-required", null);
        var offers = new ServerOffers(_store, ask: Ask);
        var failure = await Assert.ThrowsAsync<AdmissionException>(() =>
            offers.AuthorizeConnectionAsync("access", text, ServerOffer.None, ct)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.AdmissionUnavailable, failure.Reason);
        var installed = await _store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
        Assert.Null(installed);

        async Task<HelloReply> Ask(ServiceTarget point, CancellationToken token)
        {
            Assert.Null(point.AdmissionDevice);
            await _store.SaveConfigAsync("access", moved, token).ConfigureAwait(false);
            return new HelloReply(first, true);
        }
    }

    [Fact]
    public async Task NoHelloIsAllowedOnlyForUnrestrictedProfiles()
    {
        var ct = TestContext.Current.CancellationToken;
        var text = Config("access");
        await _store.SaveConfigAsync("access", text, ct).ConfigureAwait(false);
        var response = new HelloReply(null, false);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(response));
        var retained = await offers.AuthorizeConnectionAsync("access", text, ServerOffer.None, ct).ConfigureAwait(false);
        Assert.Equal(text, retained);
        var restricted = AdmissionOffer(null, null);
        var failure = await Assert.ThrowsAsync<AdmissionException>(() =>
            offers.AuthorizeConnectionAsync("access", text, restricted, ct)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.AdmissionUnavailable, failure.Reason);
    }

    [Theory]
    [InlineData("device-id-required", ConnectFailureReason.DeviceIdRequired)]
    [InlineData("device-mismatch", ConnectFailureReason.DeviceMismatch)]
    [InlineData("amneziageo-required", ConnectFailureReason.AmneziaGeoRequired)]
    [InlineData("access-unavailable", ConnectFailureReason.AdmissionUnavailable)]
    [InlineData("other", ConnectFailureReason.AdmissionUnavailable)]
    [InlineData(null, ConnectFailureReason.AdmissionUnavailable)]
    public void AdmissionRefusalsAreLocalized(string? code, ConnectFailureReason reason)
    {
        var text = Config("access");
        var offer = AdmissionOffer(code, null);
        var admission = offer.Features["admission"];
        var failure = Assert.Throws<AdmissionException>(() => ServerOffers.ApplyAdmission(text, admission));
        var message = $"Admission_{reason}";
        Assert.Equal(reason, failure.Reason);
        Assert.Equal(message, failure.Message);
        var retry = ConnectRetry.IsTransient(reason);
        Assert.False(retry);
    }

    [Fact]
    public void ExplicitlyDisabledAdmissionKeepsTheOriginal()
    {
        var config = Config("access");
        var policy = new { bindDevice = false, amneziaGeoOnly = false };
        var admission = JsonSerializer.SerializeToElement(policy);
        var retained = ServerOffers.ApplyAdmission(config, admission);
        Assert.Equal(config, retained);
    }

    [Theory]
    [InlineData("panel.example", true, true)]
    [InlineData("foreign.example", true, false)]
    [InlineData("panel.example", false, false)]
    public async Task AdmissionTicketStaysWithTheNativeMember(
        string host,
        bool matching,
        bool expected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var signer = new XraySignedHelloTests();
        var address = $"https://{host}/api/hello";
        var profile = matching ? Guid.Parse("3fe8a63f-7163-4843-9dfa-3759f177d190") : Guid.NewGuid();
        var link = signer.Export(Alternate, address, profile: profile);
        using var panel = new CatalogHandler { NorthLinks = link };
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var result = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.Equal(expected, result.Ack.Ok);
        Assert.True(panel.ClientOnly);
        Assert.False(panel.SawDevice);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        if (!expected)
        {
            Assert.Empty(members);
            return;
        }

        var selected = members.Single(member => member.MemberId == North);
        var saved = _library.Text(selected.ConfigName);
        Assert.Equal(link, saved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdmissionRequiresThePersonalIssuer(bool sameIssuer)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var foreign = new PersonalPanel();
        var issuer = sameIssuer ? panel : foreign;
        var exported = issuer.ExportTicket(panel.Xray.Id);
        panel.Xray.File = exported;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        if (!sameIssuer)
        {
            Assert.DoesNotContain("North", _library.Names);
            return;
        }

        Assert.True(result.Ack.Ok, result.Ack.Message);
        var saved = _library.Text("North");
        Assert.Equal(exported, saved);
        var target = await XrayOrigin.TargetAsync(_store, "North", saved, ct).ConfigureAwait(false);
        var signed = Assert.IsType<SignedXrayTarget>(target);
        Assert.Equal(panel.Xray.Id, signed.Ticket.Profile);
    }

    [Fact]
    public void ConnectionIdentityIsSealedAndExcludedFromRefresh()
    {
        var text = Config("access");
        var target = ConfigServices.Target(text)!;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var token = ServiceToken.Make(target.PrivateKey, target.ServerKey, now);
        var point = target with { Connecting = true, AdmissionDevice = "sample-device" };
        var connection = Claims(point);
        var hwid = connection.GetProperty("hwid").GetString();
        var client = connection.GetProperty("client").GetString();
        var connecting = connection.GetProperty("connect").GetBoolean();
        Assert.Equal("sample-device", hwid);
        Assert.Equal("AmneziaGeo", client);
        Assert.True(connecting);
        var background = Claims(target);
        var received = background.TryGetProperty("hwid", out _) || background.TryGetProperty("connect", out _);
        Assert.False(received);

        JsonElement Claims(ServiceTarget request)
        {
            var json = ServiceToken.Hello(token, request);
            Assert.DoesNotContain("sample-device", json);
            using var document = JsonDocument.Parse(json);
            var says = document.RootElement.GetProperty("says");
            var iv = says.GetProperty("iv").GetString()!;
            var data = says.GetProperty("data").GetString()!;
            var bytes = ServiceToken.Open(target.PrivateKey, target.ServerKey, token.Nonce, iv, data, ServiceToken.SaysContext);
            Assert.NotNull(bytes);
            using var claims = JsonDocument.Parse(bytes);
            return claims.RootElement.Clone();
        }
    }

    private static ServerOffer AdmissionOffer(string? error, string? credential)
    {
        var values = new { bindDevice = true, amneziaGeoOnly = false, credential, error };
        var data = JsonSerializer.SerializeToElement(values);
        var features = new Dictionary<string, JsonElement> { ["admission"] = data };
        return new ServerOffer("1", "sample", features);
    }
}

public sealed partial class XraySignedHelloTests
{
    [Theory]
    [InlineData(Link)]
    [InlineData("trojan://p%40ss%3Aword@a.example:443?security=tls&type=ws#name")]
    [InlineData("vmess://eyJ2IjoiMiIsImFkZCI6Im5vZGUuZXhhbXBsZSIsInBvcnQiOjQ0MywiaWQiOiIyNDUwN2U2NS1hMDExLTQ4OGYtOGZmMS1mOGE5NjA1MzQ3NzcifQ==")]
    public void AdmissionUpdatesOnlyTheRuntimeCredential(string text)
    {
        var credential = Guid.NewGuid().ToString("D");
        var value = new { credential, bindDevice = true };
        var admission = JsonSerializer.SerializeToElement(value);
        var original = XrayLinkCodec.TryRead(text, out var before);
        Assert.True(original);
        var result = ServerOffers.ApplyAdmission(text, admission);
        var valid = XrayLinkCodec.TryRead(result, out var after);
        Assert.True(valid);
        var changed = XrayLinkCodec.Credential(after);
        Assert.Equal(credential, changed);
        Assert.Equal(before.Host, after.Host);
        Assert.Equal(before.Port, after.Port);
        Assert.Equal(before.Scheme, after.Scheme);
        Assert.Equal(before.Query, after.Query);
    }

    [Theory]
    [InlineData("unpublished", false)]
    [InlineData("revoked", true)]
    public void AdmissionRespectsSignedSubscriptionStatus(string status, bool refused)
    {
        var ticket = ReadTicket();
        var body = Reply(ticket, status);
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.NotNull(answer);
        var reply = new HelloReply(null, true) { SignedAnswer = answer };
        if (refused)
        {
            Assert.Throws<AdmissionException>(() => ServerOffers.WithoutOffer(Link, reply, false));
            return;
        }

        var retained = ServerOffers.WithoutOffer(Link, reply, false);
        Assert.Equal(Link, retained);
    }

    [Fact]
    public void SignedAdmissionDoesNotNeedSubscriptionOrRoutes()
    {
        var ticket = ReadTicket();
        var profile = new
        {
            ticket.Issuer, ticket.Node, ticket.Profile, ticket.Subscription, ticket.Member,
            variants = new[] { ticket.Fingerprint },
        };
        var admission = new { bindDevice = true, error = "device-mismatch" };
        var features = new { xrayProfile = profile, admission };
        var offer = new { server = "amneziageo", version = "1", client = "sample", features };
        var data = new
        {
            purpose = "xray-hello-response-v1", ticket.Issuer, ticket.Node, ticket.Profile, ticket.Fingerprint,
            ticket.Subscription, nonce = _nonce, revision = _now.ToUnixTimeMilliseconds(), issuedAt = _now, status = "offered", offer,
        };
        var body = Sign(_issuer, _owner, data);
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.NotNull(answer?.Offer);
        var decision = answer.Offer.Features["admission"];
        var failure = Assert.Throws<AdmissionException>(() => ServerOffers.ApplyAdmission(Link, decision));
        Assert.Equal(ConnectFailureReason.DeviceMismatch, failure.Reason);
    }
}
