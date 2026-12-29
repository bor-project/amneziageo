using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private const string OldAwg = "local-office";
    private const string OldXray = "local-north";
    private const string LegacyXray = "xray-11111111-2222-3333-4444-555555555555";

    private static void AssignPair(PersonalPanel panel)
    {
        panel.Awg.LegacyMember = "71";
        panel.Xray.Server = panel.Awg.Server;
        panel.Xray.LegacyMember = LegacyXray;
    }

    private async Task SeedPairAsync(PersonalPanel panel, CancellationToken ct)
    {
        var original = Config("Office") + "\n# local";
        await _library.AddAsync(OldAwg, original, ct).ConfigureAwait(false);
        await _library.AddAsync(OldXray, Vless, ct).ConfigureAwait(false);
        await _store.SaveConfigAsync(OldAwg, original, ct).ConfigureAwait(false);
        await _store.SaveConfigAsync(OldXray, Vless, ct).ConfigureAwait(false);
        var dns = new ConfigDns(OldXray, "192.0.2.42");
        var proxy = new ConfigTransport(OldAwg, true, 1340, WebSocketHost: "my.example");
        await _store.SetConfigDnsAsync(dns, ct).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(proxy, ct).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, OldAwg, 17, ct).ConfigureAwait(false);
        var link = panel.ExportLegacy();
        var trusted = await XrayOrigin.ImportAsync(_store, OldXray, link, ct, Vless).ConfigureAwait(false);
        Assert.True(trusted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdoptionKeepsRunningCardsAndLocalOrderAfterRestartAndLostReceipt(bool awgFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { LoseReport = true };
        AssignPair(panel);
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        var original = _library.Text(OldAwg);
        var primary = awgFirst ? OldAwg : OldXray;
        var reserve = awgFirst ? OldXray : OldAwg;
        panel.Xray.Priority = awgFirst ? 0 : 1;
        panel.Awg.Priority = awgFirst ? 1 : 0;
        var runtime = new RunningLibrary(_library) { Active = primary };
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(first.Ack.Ok);
        Assert.True(first.Ack.SubscriptionSaved);
        Assert.Empty(first.Rewritten);
        Assert.Empty(first.Reconnect);
        Assert.Equal(0, first.Added);
        Assert.Equal(primary, runtime.Active);
        Assert.Empty(_library.Dropped);
        panel.LoseReport = false;
        var restarted = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var again = await EnrollAsync(restarted, panel, ct).ConfigureAwait(false);
        Assert.True(again.Ack.Ok, again.Ack.Message);
        Assert.Equal(0, again.Added);
        Assert.Empty(again.Rewritten);
        Assert.Equal(2, panel.Reports.Count);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Equal(2, _library.Names.Count);
        var current = _library.Text(OldAwg);
        Assert.Equal(original, current);
        var route = await ConfigRouting.SelectedListAsync(_store, OldAwg, ct).ConfigureAwait(false);
        var transport = await _store.GetConfigTransportAsync(OldAwg, ct).ConfigureAwait(false);
        var dns = await _store.GetConfigDnsAsync(OldXray, ct).ConfigureAwait(false);
        Assert.Equal(17L, route);
        Assert.NotNull(transport);
        Assert.True(transport.UseWebSocket);
        Assert.Equal(1340, transport.Mtu);
        Assert.Equal("my.example", transport.WebSocketHost);
        Assert.Equal("192.0.2.42", dns?.Servers);

        var slots = await PersonalPriorities.ResolveAsync(_store, runtime.Recommendations, ct).ConfigureAwait(false);
        Assert.Equal(2, slots.Count);
        Assert.All(slots, slot => Assert.True(slot.PreserveOrder));
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { primary, reserve };
        fleet.SetOrder(order);
        fleet.Add(primary);
        fleet.Recommend(slots);
        Assert.Equal(order, fleet.Order);
        Assert.Equal(primary, fleet.Carrier);

        var gone = awgFirst ? panel.Awg : panel.Xray;
        gone.Present = false;
        gone.Withdrawn = 1;
        panel.Version++;
        var running = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var withdrawn = await running.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(withdrawn.Ack.Ok, withdrawn.Ack.Message);
        var dropped = Assert.Single(withdrawn.Dropped);
        Assert.Equal(primary, dropped);
        Assert.Equal(reserve, runtime.Active);
        var remaining = Assert.Single(_library.Names);
        Assert.Equal(reserve, remaining);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalOrderChangesAfterAdoptionUnlessManuallyAssigned(bool pinned)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        AssignPair(panel);
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        var runtime = new RunningLibrary(_library);
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { OldAwg, "unrelated", OldXray };
        fleet.SetOrder(order);
        fleet.Add(OldAwg);
        fleet.Add(OldXray);
        if (pinned)
        {
            await PersonalPriorities.RememberAsync(_store, fleet, [OldAwg], ct).ConfigureAwait(false);
        }

        await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var restarted = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        panel.Xray.Priority = 0;
        panel.Awg.Priority = 1;
        panel.Version++;
        var result = await restarted.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        Assert.Empty(result.Rewritten);
        Assert.Empty(result.Reconnect);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        var slots = await PersonalPriorities.ResolveAsync(_store, runtime.Recommendations, ct).ConfigureAwait(false);
        fleet.Recommend(slots);
        var expected = pinned ? order : [OldXray, "unrelated", OldAwg];
        Assert.Equal(expected, fleet.Order);
        Assert.Equal(expected[0], fleet.Carrier);
        var snapshot = fleet.Snapshot();
        var restored = new FleetControl(live);
        restored.Restore(snapshot);
        Assert.Equal(expected[0], restored.Carrier);
        Assert.Equal(expected, restored.Order);
    }

    [Fact]
    public async Task AdoptionReplacesOnlyTheVerifiedHelloSourceAndHandlesDefaultNameCollision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        AssignPair(panel);
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        var old = new Subscription("issuer.example", "https://issuer.example/sub/old", FromHello: true);
        var text = _library.Text(OldAwg);
        var key = SubscriptionMerge.KeyRemark(text);
        var member = new SubscriptionMember(old.Name, key, OldAwg);
        await _store.SaveSubscriptionAsync(old, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);
        var foreign = new Subscription("external", "https://outside.example/list");
        await _store.SaveSubscriptionAsync(foreign, ct).ConfigureAwait(false);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var args = new[] { panel.Invitation };
        var outcome = await service.AddAsync(args, ct).ConfigureAwait(false);
        Assert.True(outcome.Ack.Ok, outcome.Ack.Message);
        var sources = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, sources.Count);
        Assert.Contains(foreign, sources);
        Assert.DoesNotContain(old, sources);
        var delayed = await _refresher.RefreshAsync(old, ct).ConfigureAwait(false);
        Assert.False(delayed.Ok);
        var unchanged = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.DoesNotContain(old, unchanged);
        var rows = await _store.ListSubscriptionMembersAsync(outcome.Name, ct).ConfigureAwait(false);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, item => item.ConfigName == OldAwg && item.MemberId == panel.Awg.Id.ToString("D"));
        Assert.Contains(rows, item => item.ConfigName == OldXray && item.MemberId == panel.Xray.Id.ToString("D"));
    }

    [Theory]
    [InlineData("foreign")]
    [InlineData("shared")]
    [InlineData("duplicate")]
    [InlineData("peer")]
    [InlineData("credential")]
    [InlineData("issuer")]
    [InlineData("stale")]
    [InlineData("member")]
    public async Task AdoptionRejectsConflictsWithoutTransferringHalfOfThePair(string issue)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var other = new PersonalPanel();
        AssignPair(panel);
        var origin = issue == "issuer" ? other : panel;
        await SeedPairAsync(origin, ct).ConfigureAwait(false);
        var oldUrl = issue == "foreign" ? "https://foreign.example/list" : "https://issuer.example/list";
        var old = new Subscription("previous", oldUrl, FromHello: true);
        var stored = new SubscriptionMember(old.Name, "71", OldAwg)
        {
            Profile = new SubscriptionProfile("71", 0),
        };
        await _store.SaveSubscriptionAsync(old, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(stored, ct).ConfigureAwait(false);
        var original = _library.Text(OldAwg);
        if (issue == "duplicate")
        {
            await _library.AddAsync("duplicate", Vless, ct).ConfigureAwait(false);
        }
        else if (issue == "shared")
        {
            var sibling = new SubscriptionMember(old.Name, "72", "elsewhere");
            await _store.SaveSubscriptionMemberAsync(sibling, ct).ConfigureAwait(false);
        }
        else if (issue == "credential")
        {
            var text = Config("other-key");
            panel.Awg.File = Link(text);
        }
        else if (issue == "peer")
        {
            var newPeer = ClientKey("foreign-server");
            var changed = original.Replace(ServerKey, newPeer, StringComparison.Ordinal);
            panel.Awg.File = Link(changed);
        }
        else if (issue == "member")
        {
            panel.Xray.LegacyMember = "xray-22222222-2222-3333-4444-555555555555";
        }
        else if (issue == "stale")
        {
            await _store.SaveConfigAsync(OldXray, Alternate, ct).ConfigureAwait(false);
        }

        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        Assert.Empty(result.Rewritten);
        Assert.Empty(result.Dropped);
        Assert.Empty(panel.Reports);
        var active = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.Empty(active);
        var members = await _store.ListSubscriptionMembersAsync(old.Name, ct).ConfigureAwait(false);
        Assert.Contains(stored, members);
        var sources = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Contains(old, sources);
        var saved = Assert.Single(sources, source => source.Name == PersonalName);
        Assert.Equal(SubscriptionEntry.AdoptionConflict, saved.LastError);
        var held = _library.Text(OldAwg);
        var otherText = _library.Text(OldXray);
        Assert.Equal(original, held);
        Assert.Equal(Vless, otherText);
    }

    [Fact]
    public async Task AdoptionWaitsForVerifiedFilesAndRecoversAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Offline = true };
        AssignPair(panel);
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var failed = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        var none = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(none);
        panel.Offline = false;
        panel.Xray.Fail = true;
        var missing = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(missing.Ack.Ok);
        var before = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        Assert.Empty(before);
        panel.Xray.Fail = false;
        var restarted = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var recovered = await restarted.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(recovered.Ack.Ok, recovered.Ack.Message);
        Assert.Equal(0, recovered.Added);
        Assert.Equal(2, _library.Names.Count);
    }

    [Fact]
    public async Task AdoptionAddsOnlyMissingProfilesAndKeepsLocalNamesWhenServerRenamesItems()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        AssignPair(panel);
        var text = Config("Office");
        await _library.AddAsync(OldAwg, text, ct).ConfigureAwait(false);
        var unrelated = Config("other-key");
        await _library.AddAsync(panel.Xray.Name, unrelated, ct).ConfigureAwait(false);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Equal(1, first.Added);
        Assert.Equal(3, _library.Names.Count);
        var sibling = _library.Text("North");
        Assert.Equal(unrelated, sibling);
        var xray = _library.Text("North-2");
        Assert.Equal(Vless, xray);
        panel.Awg.Name = "Office2";
        panel.Xray.Name = "North2";
        panel.Version++;
        var update = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        Assert.Empty(update.Rewritten);
        Assert.Empty(update.Reconnect);
        Assert.Equal(0, update.Added);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Contains(OldAwg, _library.Names);
        Assert.Contains("North-2", _library.Names);
    }

    [Fact]
    public async Task ConcurrentAdoptionReadsTheFirstSignedPairOnlyOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        AssignPair(panel);
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        using var http = SubscriptionHttp.For(panel);
        var one = PersonalService(http);
        var two = PersonalService(http);
        var first = EnrollAsync(one, panel, ct);
        var second = EnrollAsync(two, panel, ct);
        var outcomes = await Task.WhenAll(first, second).ConfigureAwait(false);
        Assert.All(outcomes, outcome => Assert.True(outcome.Ack.Ok, outcome.Ack.Message));
        Assert.Single(panel.Reports);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        var rows = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, _library.Names.Count);
    }

    [Fact]
    public async Task WithoutLegacyAssignmentExistingCardsRemainIndependent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        await SeedPairAsync(panel, ct).ConfigureAwait(false);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var regular = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(regular.Ack.Ok, regular.Ack.Message);
        Assert.Equal(2, regular.Added);
        var memberships = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        Assert.DoesNotContain(memberships, member => member.ConfigName is OldAwg or OldXray);
    }
}
#pragma warning restore xUnit1030
