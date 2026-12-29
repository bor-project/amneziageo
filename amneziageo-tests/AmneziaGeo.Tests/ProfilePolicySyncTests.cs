using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(NativeUrl)]
    [InlineData(NativeXrayUrl)]
    public async Task ProfilePolicyRefreshesNativeLinksWithoutChangingTheirText(string address)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        var issuer = Guid.NewGuid();
        var northId = North[5..];
        var id = Guid.Parse(northId);
        var mtu = PolicySamples.Section("mtu", "1390");
        var first = PolicySamples.Personal(issuer, id, "xray", 1, mtu);
        panel.NorthPolicy = first;
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var added = await service.AddAsync([address, "native"], ct).ConfigureAwait(false);
        Assert.True(added.Ack.Ok, added.Ack.Message);
        Assert.True(panel.RequestedSettings);
        var link = _library.Text("North");
        Assert.Equal(Vless, link);
        var original = await ServerOfferStore.ReadAsync(_store, "North", link, ct).ConfigureAwait(false);
        var profile = ClientProfileSettings.Resolve("North", link, null, null, original);
        Assert.Equal(1390, profile.Transport?.Mtu);
        Assert.Equal(ProfileChoice.Mtu, profile.Locked);
        var other = _library.Text("South");
        var independent = await ServerOfferStore.ReadAsync(_store, "South", other, ct).ConfigureAwait(false);
        Assert.Null(independent.Policy);

        panel.NorthPolicy = first with { Revision = 2 };
        var unchanged = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(unchanged.Ack.Ok, unchanged.Ack.Message);
        Assert.Empty(unchanged.Reconnect);
        var invalid = first with { Revision = 3, Profile = South[5..] };
        foreach (var rejected in new[] { first, invalid, invalid with { Profile = northId, Issuer = Guid.NewGuid() }, null })
        {
            panel.NorthPolicy = rejected;
            var failure = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
            Assert.False(failure.Ack.Ok);
            var held = await ServerOfferStore.ReadAsync(_store, "North", link, ct).ConfigureAwait(false);
            Assert.Equal(2, held.Policy?.Revision);
            Assert.True(held.PolicyPending);
        }

        panel.NorthPolicy = first with { Revision = 3, Sections = [] };
        var update = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        Assert.Equal(["North"], update.Reconnect);
        var cleared = await ServerOfferStore.ReadAsync(_store, "North", link, ct).ConfigureAwait(false);
        Assert.Empty(cleared.Policy!.Sections);
        Assert.False(cleared.PolicyPending);
        var final = _library.Text("North");
        Assert.Equal(link, final);
    }

    [Fact]
    public async Task ProfilePolicyFollowsPersonalIssuerAcrossIndependentMembers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var issuer = panel.Awg.Server;
        Assert.NotEqual(issuer, panel.Xray.Server);
        var first = PolicySamples.Section("mtu", "1390");
        var second = PolicySamples.Section("mtu", "1440");
        var hold = PolicySamples.Section("hold", "1");
        panel.Awg.Policy = PolicySamples.Personal(issuer, panel.Awg.Id, "awg", 1, first, hold);
        panel.Xray.Policy = PolicySamples.Personal(issuer, panel.Xray.Id, "xray", 1, second);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var enrolled = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(enrolled.Ack.Ok, enrolled.Ack.Message);
        var north = _library.Text("North");
        var office = _library.Text("Office");
        var original = await ServerOfferStore.ReadAsync(_store, "Office", office, ct).ConfigureAwait(false);
        var officeState = ClientProfileSettings.Resolve("Office", office, null, null, original);
        Assert.True(officeState.Transport?.HoldTraffic);
        Assert.Equal(1390, officeState.Transport?.Mtu);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var same = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(same.Ack.Ok, same.Ack.Message);
        Assert.Empty(same.Reconnect);
        var offer = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        var tunnel = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Client);
        var local = new ConfigTransport("North", false, 1300, MtuMode: MtuMode.Custom) { XrayTun = tunnel };
        var settings = ClientProfileSettings.Resolve("North", north, local, null, offer);
        var effective = XrayTunSettings.Resolve(settings.Transport);
        Assert.Equal(1440, effective.Mtu);
        Assert.Equal(tunnel, settings.Transport?.XrayTun);
        Assert.Equal(ProfileChoice.Mtu, settings.Locked);
        await _store.SetConfigTransportAsync(local, ct).ConfigureAwait(false);
        var args = new[] { "North", "1320", "", "", "", "", "", "" };
        var refused = await ProfileChoiceCommands.SetAsync(_store, args, _library.TextAsync, ct).ConfigureAwait(false);
        Assert.False(refused.Ok);
        var preserved = await _store.GetConfigTransportAsync("North", ct).ConfigureAwait(false);
        Assert.Equal(1300, preserved?.Mtu);

        panel.Version++;
        var different = PolicySamples.Section("mtu", "1410");
        panel.Xray.Policy = PolicySamples.Personal(panel.Xray.Server, panel.Xray.Id, "xray", 2, different);
        var forged = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(forged.Ack.Ok);
        var retained = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(1, retained.Policy?.Revision);
        Assert.True(retained.PolicyPending);

        panel.Version++;
        var recommendation = PolicySamples.Section("mtu", "1410", false);
        panel.Xray.Policy = PolicySamples.Personal(issuer, panel.Xray.Id, "xray", 2, recommendation);
        var updated = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(updated.Ack.Ok, updated.Ack.Message);
        Assert.Equal(["North"], updated.Reconnect);
        var now = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.False(now.PolicyPending);
        var current = ClientProfileSettings.Resolve("North", north, local, null, now);
        Assert.Equal(1300, current.Transport?.Mtu);
        Assert.Equal(ProfileChoice.None, current.Locked);
        Assert.Equal(1, panel.Xray.Requests);
        var other = await ServerOfferStore.ReadAsync(_store, "Office", office, ct).ConfigureAwait(false);
        Assert.Equal(1, other.Policy?.Revision);
        Assert.True(original.SamePolicy(other));
    }
}
#pragma warning restore xUnit1030

public sealed partial class XraySignedHelloTests
{
    [Fact]
    public void ProfilePolicyUsesTheOriginalTicketForStandaloneXray()
    {
        var ticket = ReadTicket();
        var target = new SignedXrayTarget(ticket);
        var mtu = PolicySamples.Section("mtu", "1420");
        var policy = PolicySamples.Personal(ticket.Issuer, ticket.Profile, "xray", 3, mtu);
        var features = new
        {
            xrayProfile = new
            {
                ticket.Issuer, ticket.Node, ticket.Profile, ticket.Subscription, ticket.Member,
                variants = new[] { ticket.Fingerprint },
            },
            clientSettings = policy,
        };
        var offer = new { server = "amneziageo", version = "1", client = "sample", features };
        var revision = _now.ToUnixTimeMilliseconds();
        var data = new
        {
            purpose = "xray-hello-response-v1", ticket.Issuer, ticket.Node, ticket.Profile, ticket.Fingerprint,
            ticket.Subscription, nonce = _nonce, revision, issuedAt = _now, status = "offered", offer,
        };
        var body = Sign(_issuer, _owner, data);
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.NotNull(answer?.Offer);
        var actual = ProfilePolicy.Reconcile(answer.Offer, null, target);
        Assert.True(policy.SameContent(actual.Policy));
        var settings = ClientProfileSettings.Resolve("North", Link, null, null, actual);
        var tunnel = XrayTunSettings.Resolve(settings.Transport);
        Assert.Equal(1420, tunnel.Mtu);
        var impostor = Guid.NewGuid();
        var foreign = policy with { Issuer = impostor };
        var reply = PolicySamples.Reply(foreign);
        var denied = ProfilePolicy.Reconcile(reply.Offer!, null, target);
        Assert.True(denied.PolicyPending);
        Assert.Null(denied.Policy);
    }
}
