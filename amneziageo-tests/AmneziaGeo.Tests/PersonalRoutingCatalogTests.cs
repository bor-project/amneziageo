using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private const string OfficeCatalog = """
        {"presets":{"lists":[{"id":"work","name":"Office","rules":["proxy|geosite:youtube"],"readOnly":true}],"only":true},"sources":{"items":[{"name":"geoip","kind":"geoip","url":"https://geo.example/db.dat"}]}}
        """;

    [Fact]
    public async Task PersonalRoutingCatalogIsSharedAcrossProfilesAndSurvivesRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var now = DateTimeOffset.UtcNow;
        PublishRouting(panel, OfficeCatalog, now);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Equal(1, panel.CatalogRequests);
        var stored = await Stored().ConfigureAwait(false);
        var initial = stored.Personal!.RoutingCatalog;
        Assert.NotNull(initial);
        Assert.Equal(panel.RoutingCatalog, initial.Stamp);
        Assert.Equal(OfficeCatalog, initial.Payload);

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var repeat = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(repeat.Ack.Ok, repeat.Ack.Message);
        panel.Version++;
        var later = now.AddMinutes(1);
        PublishRouting(panel, OfficeCatalog, later);
        var renewed = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(renewed.Ack.Ok, renewed.Ack.Message);
        var current = await Stored().ConfigureAwait(false);
        Assert.Equal(later, current.Personal!.RoutingCatalog!.Stamp.Updated);
        Assert.Equal(1, panel.CatalogRequests);

        panel.Version++;
        var removedAt = now.AddMinutes(2);
        PublishRouting(panel, string.Empty, removedAt);
        var removed = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(removed.Ack.Ok, removed.Ack.Message);
        var result = await Stored().ConfigureAwait(false);
        var catalog = result.Personal!.RoutingCatalog;
        Assert.NotNull(catalog);
        Assert.Equal("removed", catalog.Stamp.State);
        Assert.Empty(catalog.Payload);
        Assert.Equal(1, panel.CatalogRequests);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        var expected = new long[] { 1, 2, 3 };
        Assert.Equal(expected, panel.Reports);
    }

    [Fact]
    public async Task PersonalRoutingCatalogMustVerifyBeforeAcknowledgingANewVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var now = DateTimeOffset.UtcNow;
        PublishRouting(panel, OfficeCatalog, now);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);

        panel.Version++;
        var later = now.AddMinutes(1);
        var changed = OfficeCatalog.Replace("Office", "Transport", StringComparison.Ordinal);
        PublishRouting(panel, changed, later);
        panel.CatalogPayload = OfficeCatalog;
        var corrupt = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(corrupt.Ack.Ok);
        var failed = await Stored().ConfigureAwait(false);
        Assert.Equal(2, failed.Personal!.Version);
        Assert.Equal(1, failed.Personal.AppliedVersion);
        Assert.Equal(1, failed.Personal.ReportedVersion);
        Assert.Equal(OfficeCatalog, failed.Personal.RoutingCatalog!.Payload);
        Assert.True(failed.Personal.Retry);
        Assert.Single(panel.Reports);

        panel.CatalogPayload = changed;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var retry = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var current = await Stored().ConfigureAwait(false);
        Assert.Equal(changed, current.Personal!.RoutingCatalog!.Payload);
        Assert.Equal(2, current.Personal.ReportedVersion);
        Assert.Equal(3, panel.CatalogRequests);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Equal(1, panel.NotModified);

        panel.Version++;
        PublishRouting(panel, OfficeCatalog, now);
        var stale = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(stale.Ack.Ok);
        var preserved = await Stored().ConfigureAwait(false);
        Assert.Equal(changed, preserved.Personal!.RoutingCatalog!.Payload);
        Assert.Equal(2, preserved.Personal.ReportedVersion);
        Assert.Equal(3, panel.CatalogRequests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"presets":{"lists":[],"only":false},"sources":{"items":[]}}""")]
    [InlineData("""{"presets":{"lists":[{"id":"x","name":"X","rules":[]}],"only":true},"sources":{"items":null}}""")]
    public async Task PersonalRoutingCatalogRejectsInvalidContentEvenWithASignedDigest(string payload)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var now = DateTimeOffset.UtcNow;
        PublishRouting(panel, payload, now);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        Assert.Empty(panel.Reports);
        Assert.Equal(1, panel.CatalogRequests);
        var stored = await Stored().ConfigureAwait(false);
        Assert.Null(stored.Personal!.RoutingCatalog);
        Assert.Equal(0, stored.Personal.AppliedVersion);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalRoutingCatalogWaitsForEveryProfileAndAFullRefresh(bool remove)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var now = DateTimeOffset.UtcNow;
        PublishRouting(panel, OfficeCatalog, now);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);

        var newer = remove ? string.Empty : OfficeCatalog.Replace("Office", "Transport", StringComparison.Ordinal);
        var later = now.AddMinutes(1);
        PublishRouting(panel, newer, later);
        var file = Config("Office", "changed.example:50001");
        panel.Awg.File = Link(file);
        panel.Awg.Fail = true;
        panel.Version++;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        var failed = await Stored().ConfigureAwait(false);
        Assert.Equal(OfficeCatalog, failed.Personal!.RoutingCatalog!.Payload);
        Assert.Equal(1, failed.Personal.AppliedVersion);
        Assert.Single(panel.Reports);

        panel.Awg.Fail = false;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var selected = await RetryPersonalProfileAsync(reopened, panel.Awg, ct).ConfigureAwait(false);
        Assert.True(selected.Ack.Ok, selected.Ack.Message);
        var staged = await Stored().ConfigureAwait(false);
        Assert.Equal(OfficeCatalog, staged.Personal!.RoutingCatalog!.Payload);
        Assert.Equal(1, staged.Personal.AppliedVersion);
        Assert.True(staged.Personal.Retry);
        Assert.Single(panel.Reports);

        var complete = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(complete.Ack.Ok, complete.Ack.Message);
        var applied = await Stored().ConfigureAwait(false);
        Assert.Equal(newer, applied.Personal!.RoutingCatalog!.Payload);
        Assert.Equal(panel.RoutingCatalog, applied.Personal.RoutingCatalog.Stamp);
        Assert.Equal(2, applied.Personal.AppliedVersion);
        Assert.Equal(2, applied.Personal.ReportedVersion);
        Assert.Equal(3, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
    }

    [Fact]
    public async Task PersonalRoutingRestoresMissingOriginFromVerifiedSnapshotButRejectsForeignOrigin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        var office = Assert.Single(members, member => member.ConfigName == "Office");
        var profile = office.Profile!;
        var legacy = profile with { Issuer = string.Empty, SourceId = string.Empty };
        var migrated = office with { Profile = legacy };
        await _store.SaveSubscriptionMemberAsync(migrated, ct).ConfigureAwait(false);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var retry = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var current = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        var restored = Assert.Single(current, member => member.ConfigName == "Office");
        Assert.Equal(profile.Issuer, restored.Issuer);
        Assert.Equal(profile.SourceId, restored.SourceId);
        Assert.Equal(1, panel.Awg.Requests);

        var foreign = Guid.NewGuid().ToString("D");
        var other = restored with { Profile = profile with { SourceId = foreign } };
        await _store.SaveSubscriptionMemberAsync(other, ct).ConfigureAwait(false);
        panel.Version++;
        var denied = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(denied.Ack.Ok);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Single(panel.Reports);
    }

    private static void PublishRouting(
        PersonalPanel panel,
        string payload,
        DateTimeOffset updated)
    {
        var state = payload.Length == 0 ? "removed" : "ready";
        var revision = HashText(payload);
        panel.RoutingCatalog = new PersonalCatalogStamp(state, revision, updated);
        panel.CatalogPayload = payload;
    }
}
#pragma warning restore xUnit1030
