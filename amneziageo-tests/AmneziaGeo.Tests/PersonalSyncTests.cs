using System.Text;
using System.Text.Json;
using AmneziaGeo.Cli;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private const string PersonalName = "personal";
    private static readonly string[] PersonalSource = [PersonalName];

    private SubscriptionService PersonalService(GeoHttp http) =>
        new(http, _store, _library) { XrayImportEnabled = true };

    private async Task<SubscriptionService> ReopenPersonalAsync(GeoHttp http, CancellationToken ct)
    {
        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        return PersonalService(http);
    }

    private static Task<SubscriptionOutcome> EnrollAsync(
        SubscriptionService service,
        PersonalPanel panel,
        CancellationToken ct)
    {
        var input = new[] { panel.Invitation, PersonalName };
        return service.AddAsync(input, ct);
    }

    [Fact]
    public async Task PersonalRegistrationSurvivesRestartAndRepeatImport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { State = "pending" };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var hwid = await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Empty(_library.Names);
        Assert.Empty(panel.Reports);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Endpoint, saved.Url);
        Assert.NotNull(saved.Personal);
        Assert.Equal("pending", saved.Personal.State);
        Assert.Equal(panel.Device, saved.Personal.Device);
        Assert.Equal(0, saved.Personal.AppliedVersion);
        Assert.Equal(hwid, panel.Hwid);
        var installation = panel.Installation;
        Assert.NotNull(installation);

        panel.State = "allowed";
        panel.Version++;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var approved = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(approved.Ack.Ok, approved.Ack.Message);
        Assert.Equal(2, approved.Added);
        var otherName = new[] { panel.Invitation, "duplicate" };
        var repeated = await reopened.AddAsync(otherName, ct).ConfigureAwait(false);
        Assert.True(repeated.Ack.Ok, repeated.Ack.Message);
        Assert.Equal(0, repeated.Added);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var single = Assert.Single(subscriptions);
        Assert.Equal(PersonalName, single.Name);
        Assert.Equal(panel.Device, single.Personal!.Device);
        Assert.Equal(panel.Version, single.Personal.ReportedVersion);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.Equal(2, members.Count);
        Assert.Equal(2, _library.Names.Count);
        Assert.Contains("Office", _library.Names);
        var north = _library.Text("North");
        Assert.Equal(Vless, north);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(hwid, panel.Hwid);
        Assert.Equal(installation, panel.Installation);
        var report = Assert.Single(panel.Reports);
        Assert.Equal(2, report);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalApprovalWithoutInstalledCardsArrivesAtStartupOrByNotification(bool startup)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { State = "pending" };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var outcomes = new List<SubscriptionOutcome>();
        panel.State = "allowed";
        panel.Version++;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        if (startup)
        {
            var offers = new ServerOffers(_store);
            var targets = Array.Empty<(string Config, string? Text)>();
            await reopened.AutoRefreshAsync(12, true, offers, targets, _ => Task.CompletedTask, Record, ct)
                .ConfigureAwait(false);
        }
        else
        {
            await reopened.WatchLinkedChangesAsync(_ => Task.FromResult(false), Record, ct).ConfigureAwait(false);
            Assert.Empty(outcomes);
            Assert.Empty(_library.Names);
            Assert.Equal(0, panel.Heads);
            await reopened.WatchLinkedChangesAsync(_ => Task.FromResult(true), Record, ct).ConfigureAwait(false);
            await reopened.WatchLinkedChangesAsync(_ => Task.FromResult(true), Record, ct).ConfigureAwait(false);
            Assert.Equal(2, panel.Heads);
            Assert.Equal(1, panel.NotModified);
        }

        var update = Assert.Single(outcomes);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        Assert.Equal(PersonalName, update.Name);
        Assert.Equal(2, update.Added);
        Assert.Equal(2, _library.Names.Count);
        Assert.Equal(1, panel.Registrations);
        var applied = Assert.Single(panel.Reports);
        Assert.Equal(panel.Version, applied);

        Task Record(SubscriptionOutcome result)
        {
            outcomes.Add(result);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task PersonalPartialImportRetriesOnlyFailedFileAfterNotModified()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.File = Vless + "\n" + Alternate;
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var partial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        var imported = Assert.Single(_library.Names);
        Assert.Equal("Office", imported);
        Assert.Empty(panel.Reports);
        var failed = await Stored().ConfigureAwait(false);
        Assert.Equal(1, failed.Personal!.Version);
        Assert.Equal(0, failed.Personal.AppliedVersion);
        var ack = await service.ListAsync(ct).ConfigureAwait(false);
        var rows = JsonSerializer.Deserialize<AmneziaGeo.Ipc.SubscriptionEntry[]>(ack.Message, AmneziaGeo.Ipc.IpcJson.Options);
        var subscription = Assert.Single(rows!);
        var summary = subscription.Personal;
        Assert.NotNull(summary);
        var fault = Assert.Single(summary.Profiles, item => item.State == "failed");
        Assert.Equal(panel.Xray.Id, fault.Id);
        Assert.NotEmpty(fault.Error);
        var ready = Assert.Single(summary.Profiles, item => item.State == "applied");
        Assert.Equal(panel.Awg.Id, ready.Id);
        Assert.DoesNotContain(panel.Token, ack.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(panel.Installation!, ack.Message, StringComparison.Ordinal);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);

        panel.Xray.Fail = false;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var retry = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(1, retry.Added);
        Assert.Equal(1, panel.NotModified);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(2, panel.Xray.Requests);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        var north = Assert.Single(members, member => member.Present && member.ConfigName == "North");
        Assert.Equal(panel.Xray.File, north.Variants);
        Assert.Equal(2, _library.Names.Count);
        var applied = await Stored().ConfigureAwait(false);
        Assert.Equal(1, applied.Personal!.AppliedVersion);
        Assert.Equal(1, applied.Personal.ReportedVersion);
        Assert.Empty(applied.LastError);
        var version = Assert.Single(panel.Reports);
        Assert.Equal(1, version);
    }

    [Fact]
    public async Task PersonalLostConfirmationRetriesOnlyReportAfterNotModified()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { LoseReport = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(first.Ack.Ok);
        var installed = await Stored().ConfigureAwait(false);
        Assert.Equal(1, installed.Personal!.AppliedVersion);
        Assert.Equal(0, installed.Personal.ReportedVersion);
        Assert.Single(panel.Reports);
        Assert.Equal(2, _library.Names.Count);

        panel.LoseReport = false;
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var retry = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(0, retry.Added);
        Assert.Equal(0, retry.Updated);
        Assert.Equal(1, panel.NotModified);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        var attempts = new[] { 1L, 1L };
        Assert.Equal(attempts, panel.Reports);
        var applied = await Stored().ConfigureAwait(false);
        Assert.Equal(1, applied.Personal!.ReportedVersion);
    }

    [Fact]
    public async Task PersonalPendingAndMissingFilesPreserveWorkingProfileUntilWithdrawal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var newConfig = Config("Office", "changed.example:51999");
        panel.Awg.File = Link(newConfig);
        panel.Xray.Pending = true;
        panel.Version++;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(partial.Ack.Ok, partial.Ack.Message);
        var office = _library.Text("Office");
        var north = _library.Text("North");
        Assert.Contains("changed.example:51999", office);
        Assert.Equal(Vless, north);
        var applied = await Stored().ConfigureAwait(false);
        Assert.Equal(2, applied.Personal!.Version);
        Assert.Equal(1, applied.Personal.AppliedVersion);
        Assert.Single(panel.Reports);

        panel.Xray.Present = false;
        panel.Version++;
        var missing = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(missing.Ack.Ok, missing.Ack.Message);
        Assert.Empty(_library.Dropped);
        var retained = _library.Text("North");
        Assert.Equal(Vless, retained);
        panel.Xray.Pending = false;
        panel.Xray.Present = true;
        panel.Xray.File = Alternate;
        panel.Version++;
        var returned = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(returned.Ack.Ok, returned.Ack.Message);
        Assert.Equal(0, returned.Added);
        Assert.Equal(2, _library.Names.Count);
        var changed = _library.Text("North");
        Assert.Equal(Alternate, changed);
        var reported = await Stored().ConfigureAwait(false);
        Assert.Equal(4, reported.Personal!.ReportedVersion);
    }

    [Fact]
    public async Task PersonalMirrorReplacesRemovedOriginAndConfirmsChangesAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { AdvertiseOrigin = true, OfferMirror = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);

        panel.OriginRemoved = true;
        panel.AdvertiseOrigin = false;
        panel.Xray.File = Alternate;
        panel.Version++;
        var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        var current = _library.Text("North");
        Assert.Equal(Alternate, current);
        Assert.Equal(2, panel.Xray.Requests);
        Assert.Equal(1, panel.Awg.Requests);

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        panel.Awg.Present = false;
        panel.Awg.Withdrawn = 1;
        panel.Version++;
        var updated = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(updated.Ack.Ok, updated.Ack.Message);
        var dropped = Assert.Single(updated.Dropped);
        Assert.Equal("Office", dropped);
        var reports = new[] { 1L, 2L, 3L };
        Assert.Equal(reports, panel.Reports);
        Assert.Equal(1, panel.Registrations);
    }

    [Fact]
    public async Task PersonalMirrorCannotRestoreAnOlderSignedSnapshotAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { OfferMirror = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        panel.Xray.File = Alternate;
        panel.Version++;
        var refreshed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(refreshed.Ack.Ok, refreshed.Ack.Message);
        var before = await Stored().ConfigureAwait(false);
        Assert.Equal(2, before.Personal!.ReportedVersion);

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        panel.Offline = true;
        panel.MirrorVersion = 1;
        var stale = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(stale.Ack.Ok);
        Assert.True(panel.MirrorRequests > 0);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(before.Personal.Version, saved.Personal!.Version);
        Assert.Equal(before.Offered, saved.Offered);
        Assert.Equal(before.Revision, saved.Revision);
        var current = _library.Text("North");
        Assert.Equal(Alternate, current);
        Assert.Equal(2, panel.Xray.Requests);
        var reports = new[] { 1L, 2L };
        Assert.Equal(reports, panel.Reports);

        panel.MirrorVersion = null;
        panel.Version++;
        panel.Xray.File = Other;
        var recovered = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(recovered.Ack.Ok, recovered.Ack.Message);
        var newest = _library.Text("North");
        Assert.Equal(Other, newest);
        var delivered = await Stored().ConfigureAwait(false);
        Assert.Equal(3, delivered.Personal!.ReportedVersion);
        Assert.Equal(1, panel.Registrations);
    }

    [Fact]
    public async Task PersonalStaleMirrorCannotHideAWithdrawalFromAnotherAuthorizedMirror()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { OfferMirror = true, OfferSecondMirror = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        panel.Xray.File = Alternate;
        panel.Version++;
        var second = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(second.Ack.Ok, second.Ack.Message);

        panel.Offline = true;
        panel.MirrorVersion = 1;
        panel.Awg.Present = false;
        panel.Awg.Withdrawn = 1;
        panel.Version++;
        var updated = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(updated.Ack.Ok, updated.Ack.Message);
        Assert.True(panel.MirrorRequests > 0);
        Assert.True(panel.SecondMirrorRequests > 0);
        var revoked = Assert.Single(updated.Dropped);
        Assert.Equal("Office", revoked);
        var retained = Assert.Single(_library.Names);
        Assert.Equal("North", retained);
        var current = _library.Text(retained);
        Assert.Equal(Alternate, current);
        Assert.Equal(2, panel.Xray.Requests);
        var reports = new[] { 1L, 2L, 3L };
        Assert.Equal(reports, panel.Reports);
    }

    [Fact]
    public async Task PersonalApprovalWithoutXrayAppliesAwgAndRetriesAfterEngineBecomesAvailable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { State = "pending" };
        using var http = SubscriptionHttp.For(panel);
        var limited = new SubscriptionService(http, _store, _library) { XrayImportEnabled = false };
        var first = await EnrollAsync(limited, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        panel.State = "allowed";
        panel.Version++;
        var partial = await limited.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        var installed = Assert.Single(_library.Names);
        Assert.Equal("Office", installed);
        Assert.Empty(panel.Reports);
        Assert.Equal(0, panel.Xray.Requests);
        var held = await Stored().ConfigureAwait(false);
        Assert.Equal(2, held.Personal!.Version);
        Assert.Equal(0, held.Personal.AppliedVersion);

        var enabled = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var complete = await enabled.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(complete.Ack.Ok, complete.Ack.Message);
        Assert.Equal(1, complete.Added);
        Assert.Equal(1, panel.NotModified);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Contains("North", _library.Names);
        var version = Assert.Single(panel.Reports);
        Assert.Equal(2, version);
    }

    [Fact]
    public async Task PersonalConfigCheckWithoutAutoApplyStagesButDoesNotRewriteOrConfirm()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var before = _library.Text("Office");
        var replacement = Config("Office", "changed.example:51999");
        panel.Awg.File = Link(replacement);
        panel.Xray.File = Alternate;
        panel.Version++;

        var check = await service.CheckForConfigAsync("Office", ct, autoApply: false).ConfigureAwait(false);
        Assert.True(check.Ack.Ok, check.Ack.Message);
        Assert.Empty(check.Rewritten);
        var current = _library.Text("Office");
        var north = _library.Text("North");
        Assert.Equal(before, current);
        Assert.Equal(Vless, north);
        var draft = await ConfigurationUpdates.ReadAsync(_store, "Office", ct).ConfigureAwait(false);
        Assert.NotNull(draft);
        var baseline = ConfigurationRevision.Of(before);
        Assert.Equal(baseline, draft.BaseRevision);
        var held = await Stored().ConfigureAwait(false);
        Assert.Equal(2, held.Personal!.Version);
        Assert.Equal(1, held.Personal.AppliedVersion);
        var report = Assert.Single(panel.Reports);
        Assert.Equal(1, report);
    }

    [Fact]
    public async Task PersonalCredentialsStayOutOfIpcDiagnosticsAndUnprotectedStorage()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var seed = await _store.GetSettingAsync(PersonalSubscriptionState.InstallationKey, ct).ConfigureAwait(false);
        Assert.NotEmpty(seed!);
        Assert.NotEmpty(panel.Installation!);
        panel.Offline = true;
        var failed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        var list = await service.ListAsync(ct).ConfigureAwait(false);
        Assert.True(list.Ok);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Endpoint, saved.Url);
        Assert.Equal(panel.Invitation, saved.Personal!.Invitation);
        var serialized = JsonSerializer.Serialize(saved);
        var request = $"subscription {panel.Invitation}\nX-AmneziaGeo-Installation: {panel.Installation}";
        var diagnostics = DiagnosticsBundle.Redact(request);
        var cli = CliSecrets.Mask(panel.Invitation);
        _store.ClearPool();
        var bytes = await File.ReadAllBytesAsync(_dbPath, ct).ConfigureAwait(false);
        var db = Encoding.UTF8.GetString(bytes);
        var outputs = new[] { first.Ack.Message, failed.Ack.Message, list.Message, serialized, diagnostics, cli, db };
        foreach (var output in outputs)
        {
            Assert.DoesNotContain(panel.Token, output, StringComparison.Ordinal);
            Assert.DoesNotContain(panel.Installation!, output, StringComparison.Ordinal);
            Assert.DoesNotContain(seed!, output, StringComparison.Ordinal);
        }
    }
}
#pragma warning restore xUnit1030
