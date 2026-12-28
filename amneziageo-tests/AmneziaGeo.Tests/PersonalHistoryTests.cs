using System.Text.Json;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private static async Task<PersonalSubscriptionEntry> HistoryStatusAsync(
        SubscriptionService service,
        CancellationToken ct)
    {
        var response = await service.ListAsync(ct).ConfigureAwait(false);
        Assert.True(response.Ok);
        var rows = JsonSerializer.Deserialize<SubscriptionEntry[]>(response.Message, IpcJson.Options);
        var entry = Assert.Single(rows!);
        Assert.NotNull(entry.Personal);
        return entry.Personal;
    }

    [Fact]
    public async Task PersonalHistoryPersistsPartialChangesAndDoesNotClaimUnrelatedCards()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Fail = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var local = Config("independent");
        await _library.AddAsync("North", local, ct).ConfigureAwait(false);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(first.Ack.Ok);
        Assert.True(first.Ack.SubscriptionSaved);
        var partial = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        Assert.Equal(0, partial.LastSuccessAt);
        var failed = Assert.Single(partial.Profiles, profile => profile.Protocol == "xray");
        Assert.Equal("North", failed.Name);
        Assert.Empty(failed.ConfigName);
        var installed = Assert.Single(partial.Profiles, profile => profile.Protocol == "awg");
        Assert.Equal("Office", installed.ConfigName);
        Assert.Contains(partial.History, entry => entry is { Name: "Office", Protocol: "awg", State: "applied" });
        Assert.Contains(partial.History, entry => entry is { Name: "North", Protocol: "xray", State: "failed" });

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var again = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(again.Ack.Ok);
        var unchanged = await HistoryStatusAsync(reopened, ct).ConfigureAwait(false);
        Assert.Equal(partial.History, unchanged.History);
        panel.Xray.Fail = false;
        var retry = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var applied = await HistoryStatusAsync(reopened, ct).ConfigureAwait(false);
        Assert.True(applied.LastSuccessAt > 0);
        Assert.Equal(2, panel.NotModified);
        var north = Assert.Single(applied.Profiles, profile => profile.Protocol == "xray");
        Assert.NotEmpty(north.ConfigName);
        Assert.NotEqual("North", north.ConfigName);
        var success = Assert.Single(applied.History, entry => entry is { Protocol: "xray", State: "applied" });
        Assert.Equal(north.ConfigName, success.Name);
        Assert.Equal(1, success.Version);
        Assert.Single(applied.History, entry => entry.Protocol == "awg");
        var history = JsonSerializer.Serialize(applied.History);
        Assert.DoesNotContain(panel.Token, history, StringComparison.Ordinal);
        Assert.DoesNotContain(panel.Installation!, history, StringComparison.Ordinal);
        Assert.DoesNotContain(panel.Endpoint, history, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PersonalHistoryTracksApprovalDeferredUpdatesAndRenewedAccess()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { State = "pending" };
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var waiting = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        var pending = Assert.Single(waiting.History);
        Assert.Equal("pending", pending.State);
        Assert.Empty(pending.Protocol);

        panel.State = "allowed";
        panel.Version++;
        var approval = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(approval.Ack.Ok, approval.Ack.Message);
        runtime.Active = "North";
        panel.Xray.File = Alternate;
        panel.Version++;
        var changed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(changed.Ack.Ok, changed.Ack.Message);
        var staged = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        Assert.Contains(staged.History, entry => entry is { State: "allowed", Version: 2 });
        Assert.Equal("staged", staged.History[0].State);
        Assert.Equal("North", staged.History[0].Name);
        var update = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.NotNull(update);
        var accept = new[] { "North", update.Revision, update.BaseRevision };
        var applied = await service.ApplyAsync(accept, ct).ConfigureAwait(false);
        Assert.True(applied.Ack.Ok, applied.Ack.Message);

        panel.Xray.Withdrawn = 1;
        panel.Xray.Generation = 2;
        panel.Xray.Pending = true;
        panel.Version++;
        var retired = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retired.Ack.Ok, retired.Ack.Message);
        var status = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        Assert.Contains(status.History, entry => entry is { Name: "North", State: "applied", Version: 3 });
        Assert.Contains(status.History, entry => entry is { Name: "North", State: "withdrawn", Version: 4 });
        var unavailable = Assert.Single(status.Profiles, profile => profile.Protocol == "xray");
        Assert.Empty(unavailable.ConfigName);
        Assert.Equal("pending", unavailable.State);
        panel.Xray.Pending = false;
        panel.Version++;
        var allowed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(allowed.Ack.Ok, allowed.Ack.Message);
        var restored = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        Assert.Contains(restored.History, entry => entry is { Name: "North", State: "applied", Version: 5 });
        var renewed = Assert.Single(restored.Profiles, profile => profile.Protocol == "xray");
        Assert.Equal("North", renewed.ConfigName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalHistoryPreservesLastSuccessAndDeduplicatesNetworkFailures(bool loseReport)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var start = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
        Assert.True(start.LastSuccessAt > 0);
        panel.Version++;
        panel.LoseReport = loseReport;
        panel.Offline = !loseReport;
        for (var index = 0; index < 2; index++)
        {
            var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
            Assert.False(result.Ack.Ok);
            var failed = await HistoryStatusAsync(service, ct).ConfigureAwait(false);
            Assert.Equal(start.LastSuccessAt, failed.LastSuccessAt);
            Assert.Single(failed.History, entry => entry is { State: "failed", Protocol: "" });
            Assert.DoesNotContain(failed.History, entry => entry.State == "recovered");
        }

        panel.Offline = false;
        panel.LoseReport = false;
        var retry = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var restored = await HistoryStatusAsync(reopened, ct).ConfigureAwait(false);
        Assert.Equal("recovered", restored.History[0].State);
        Assert.Equal(2, restored.ReportedVersion);
        var again = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(again.Ack.Ok);
        var unchanged = await HistoryStatusAsync(reopened, ct).ConfigureAwait(false);
        Assert.Equal(restored.History, unchanged.History);
    }

    [Fact]
    public async Task PersonalHistoryRetainsOnlyTheLatestChangesAcrossRestarts()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { State = "pending" };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        while (panel.Version < 35)
        {
            panel.State = panel.State == "pending" ? "unpublished" : "pending";
            panel.Version++;
            var refresh = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
            Assert.True(refresh.Ack.Ok, refresh.Ack.Message);
        }

        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var final = await HistoryStatusAsync(reopened, ct).ConfigureAwait(false);
        Assert.Equal(32, final.History.Count);
        Assert.Equal(35, final.History[0].Version);
        Assert.Equal(4, final.History[^1].Version);
        Assert.All(final.History, entry => Assert.True(entry.At > 0));
    }
}
#pragma warning restore xUnit1030
