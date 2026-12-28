using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private static Task<SubscriptionOutcome> RetryPersonalProfileAsync(
        SubscriptionService service,
        PersonalNode selected,
        CancellationToken ct)
    {
        var id = selected.Id.ToString("D");
        var args = new[] { PersonalName, id };
        return service.RetryProfileAsync(args, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalRetryRestoresOnlySelectedFileAndKeepsOtherErrorAfterRestart(bool awgFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Awg.Fail = true;
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var failed = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        Assert.Empty(_library.Names);
        var selected = awgFirst ? panel.Awg : panel.Xray;
        var other = awgFirst ? panel.Xray : panel.Awg;
        selected.Fail = false;
        other.Fail = false;

        var retry = await RetryPersonalProfileAsync(service, selected, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(1, retry.Added);
        Assert.Equal(2, selected.Requests);
        Assert.Equal(1, other.Requests);
        Assert.Equal(1, panel.NotModified);
        Assert.Empty(panel.Reports);
        var name = Assert.Single(_library.Names);
        Assert.Equal(selected.Name, name);

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var list = await reopened.ListAsync(ct).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<SubscriptionEntry[]>(list.Message, IpcJson.Options);
        var row = Assert.Single(entries!);
        var summary = row.Personal;
        Assert.NotNull(summary);
        Assert.Equal(0, summary.AppliedVersion);
        Assert.Equal(0, summary.ReportedVersion);
        var fault = Assert.Single(summary.Profiles, item => item.State == "failed");
        Assert.Equal(other.Id, fault.Id);
        Assert.NotEmpty(fault.Error);
        var installed = Assert.Single(summary.Profiles, item => item.State == "applied");
        Assert.Equal(selected.Id, installed.Id);
        Assert.Empty(installed.Error);

        var finish = await RetryPersonalProfileAsync(reopened, other, ct).ConfigureAwait(false);
        Assert.True(finish.Ack.Ok, finish.Ack.Message);
        Assert.Equal(2, panel.NotModified);
        Assert.Equal(2, selected.Requests);
        Assert.Equal(2, other.Requests);
        var report = Assert.Single(panel.Reports);
        Assert.Equal(panel.Version, report);
        var saved = await Stored().ConfigureAwait(false);
        Assert.False(saved.Personal!.Retry);
        Assert.Equal(panel.Version, saved.Personal.ReportedVersion);
    }

    [Fact]
    public async Task PersonalRetryLeavesANewerSiblingRevisionUntilExplicitRefresh()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var failed = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        var initial = _library.Text("Office");
        var next = Config("Office", "changed.example:50001");
        panel.Awg.File = Link(next);
        panel.Xray.Fail = false;
        panel.Version++;

        var retry = await RetryPersonalProfileAsync(service, panel.Xray, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(1, panel.Awg.Requests);
        var current = _library.Text("Office");
        Assert.Equal(initial, current);
        Assert.Empty(panel.Reports);
        var partial = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Version, partial.Personal!.Version);
        Assert.Equal(0, partial.Personal.AppliedVersion);

        var all = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(all.Ack.Ok, all.Ack.Message);
        var changed = Assert.Single(all.Rewritten);
        Assert.Equal("Office", changed);
        var report = Assert.Single(panel.Reports);
        Assert.Equal(panel.Version, report);
    }

    [Fact]
    public async Task PersonalRetryPreservesTheOtherCardsStagedRevisionWhenTunnelStops()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        runtime.Active = "North";
        panel.Xray.File = Alternate;
        var next = Config("Office", "changed.example:50001");
        panel.Awg.File = Link(next);
        panel.Awg.Fail = true;
        panel.Version++;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        var staged = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.NotNull(staged);

        runtime.Active = null;
        panel.Awg.Fail = false;
        var retry = await RetryPersonalProfileAsync(service, panel.Awg, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var updated = Assert.Single(retry.Rewritten);
        Assert.Equal("Office", updated);
        var current = _library.Text("North");
        Assert.Equal(Vless, current);
        var pending = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.Equal(staged.Revision, pending?.Revision);
        Assert.Single(panel.Reports);

        var args = new[] { "North", staged.Revision, staged.BaseRevision };
        var applied = await service.ApplyAsync(args, ct).ConfigureAwait(false);
        Assert.True(applied.Ack.Ok, applied.Ack.Message);
        var result = _library.Text("North");
        Assert.Equal(Alternate, result);
        Assert.Equal(2, panel.Reports.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalRetryHonorsSignedWithdrawalsBeforeSelectingAnyFile(bool blocked)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var partial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        panel.Awg.Present = false;
        panel.Awg.Withdrawn = 1;
        panel.Xray.Fail = false;
        panel.State = blocked ? "blocked" : "allowed";
        panel.Version++;
        var retry = await RetryPersonalProfileAsync(service, panel.Xray, ct).ConfigureAwait(false);
        var withdrawn = Assert.Single(retry.Dropped);
        Assert.Equal("Office", withdrawn);
        Assert.DoesNotContain("Office", _library.Names);
        var expectedSuccess = !blocked;
        Assert.Equal(expectedSuccess, retry.Ack.Ok);
        var requests = blocked ? 1 : 2;
        Assert.Equal(requests, panel.Xray.Requests);
        var report = Assert.Single(panel.Reports);
        Assert.Equal(panel.Version, report);
    }

    [Fact]
    public async Task PersonalRetryAfterApplyingSiblingStillShowsTheMissingFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Awg.Present = false;
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        runtime.Active = "North";
        panel.Xray.File = Alternate;
        panel.Awg.Present = true;
        panel.Awg.Fail = true;
        panel.Version++;
        var partial = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        var staged = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.NotNull(staged);

        panel.Awg.Fail = false;
        var args = new[] { "North", staged.Revision, staged.BaseRevision };
        var applied = await service.ApplyAsync(args, ct).ConfigureAwait(false);
        Assert.True(applied.Ack.Ok, applied.Ack.Message);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Single(panel.Reports);
        var list = await service.ListAsync(ct).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<SubscriptionEntry[]>(list.Message, IpcJson.Options);
        var row = Assert.Single(entries!);
        var fault = Assert.Single(row.Personal!.Profiles, profile => profile.State == "failed");
        Assert.Equal(panel.Awg.Id, fault.Id);
        Assert.NotEmpty(fault.Error);
        var retry = await RetryPersonalProfileAsync(service, panel.Awg, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(2, panel.Awg.Requests);
        Assert.Equal(2, panel.Reports.Count);
    }

    [Fact]
    public async Task PersonalRetryRemainsAvailableAfterPreviewOnAnotherConfiguration()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var partial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        panel.Xray.Fail = false;
        var preview = await service.CheckForConfigAsync("Office", ct, autoApply: false).ConfigureAwait(false);
        Assert.True(preview.Ack.Ok, preview.Ack.Message);
        Assert.Equal(1, panel.Xray.Requests);
        var list = await service.ListAsync(ct).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<SubscriptionEntry[]>(list.Message, IpcJson.Options);
        var row = Assert.Single(entries!);
        var missing = Assert.Single(row.Personal!.Profiles, profile => profile.State == "failed");
        Assert.Equal(panel.Xray.Id, missing.Id);
        Assert.Empty(panel.Reports);

        var retry = await RetryPersonalProfileAsync(service, panel.Xray, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(2, panel.Xray.Requests);
        Assert.Single(panel.Reports);
    }

    [Fact]
    public async Task PersonalRetryRefusesInvalidOrUnrelatedTargetsWithoutFullRefresh()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Awg.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var partial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(partial.Ack.Ok);
        panel.Awg.Fail = false;
        var id = panel.Awg.Id.ToString("D");
        var other = Guid.NewGuid();
        var unknown = other.ToString("D");
        var invalid = new string[][]
        {
            [], [PersonalName], ["", id], ["missing", id], [PersonalName, "wrong-id"],
            [PersonalName, unknown], [PersonalName, id, "extra"],
        };
        foreach (var args in invalid)
        {
            var result = await service.RetryProfileAsync(args, ct).ConfigureAwait(false);
            Assert.False(result.Ack.Ok);
            Assert.Empty(result.Rewritten);
        }

        Assert.Equal(0, panel.NotModified);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Empty(panel.Reports);
    }
}
#pragma warning restore xUnit1030
