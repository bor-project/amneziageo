using System.Net;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private const long GiB = 1L << 30;
    private const ulong PhoneAndLaptop = 6UL << 30;
    private const ulong Laptop = 5UL << 30;
    private const ulong LaptopAwg = 3UL << 30;
    private const ulong LaptopXray = 2UL << 30;

    [Fact]
    public async Task PersonalUsageFollowsProfileIdentityWithoutChangingRevisionOrHistory()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var enrollment = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(enrollment.Ack.Ok);
        var saved = await Stored().ConfigureAwait(false);
        var before = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.NotNull(before.Usage);
        Assert.Equal(PhoneAndLaptop, before.Usage.Total.Bytes);
        Assert.Equal(Laptop, before.Usage.Current.Bytes);
        Assert.Equal(LaptopAwg, before.Usage.Profiles[panel.Awg.Id].Bytes);
        Assert.Equal(LaptopXray, before.Usage.Profiles[panel.Xray.Id].Bytes);

        await _store.RenameSubscriptionMemberAsync("Office", "Laptop", ct).ConfigureAwait(false);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        panel.Usage = sample => sample with { Total = sample.Total with { Upload = GiB + 1 } };
        var ack = await ReadTrafficAsync(reopened, saved, ct).ConfigureAwait(false);
        var deviceId = panel.Device.ToString();
        Assert.DoesNotContain(deviceId, ack.Message);
        Assert.DoesNotContain(panel.Token, ack.Message);
        Assert.DoesNotContain(panel.Installation!, ack.Message);
        Assert.DoesNotContain("senderId", ack.Message);
        var next = ParseUsageEntry(ack);
        var current = await Stored().ConfigureAwait(false);
        Assert.NotNull(next.Usage);
        var updatedTotal = PhoneAndLaptop + 1;
        Assert.Equal(updatedTotal, next.Usage.Total.Bytes);
        var laptop = Assert.Single(next.Profiles, profile => profile.Name == "Laptop");
        Assert.Equal(LaptopAwg, next.Usage.Profiles[laptop.Id].Bytes);
        Assert.Equal(saved.Revision, current.Revision);
        Assert.Equal(saved.CheckedAt, current.CheckedAt);
        Assert.Equal(saved.Personal!.History, current.Personal!.History);
        Assert.Equal(2, panel.UsageRequests);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Single(panel.Reports);
        var bindings = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var previousRows = new[] { saved };
        var currentRows = new[] { current };
        var previousStamp = SubscriptionStamp.Compute(previousRows, bindings);
        var newStamp = SubscriptionStamp.Compute(currentRows, bindings);
        Assert.NotEqual(previousStamp, newStamp);
    }

    [Fact]
    public async Task PersonalUsageRestoresAfterOfflineAndUsesMirrorOnUnchangedIndex()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { OfferMirror = true, Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        var held = await Stored().ConfigureAwait(false);
        var first = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        var from = first.Usage!.AsOfUtc;
        panel.Offline = true;
        panel.UsageFailure = HttpStatusCode.ServiceUnavailable;
        var fetch = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(fetch.Ack.Ok);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var offline = await UsageEntryAsync(reopened, ct).ConfigureAwait(false);
        Assert.True(offline.Usage!.Stale);
        Assert.Equal(from, offline.Usage.AsOfUtc);
        Assert.Equal(PhoneAndLaptop, offline.Usage.Total.Bytes);
        panel.UsageFailure = null;
        var latest = from!.Value.AddMinutes(2);
        panel.Usage = sample => sample with { AsOfUtc = latest, Complete = false };
        var update = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok);
        var recovered = await UsageEntryAsync(reopened, ct).ConfigureAwait(false);
        Assert.False(recovered.Usage!.Stale);
        Assert.False(recovered.Usage.Complete);
        Assert.Equal(latest, recovered.Usage.AsOfUtc);
        Assert.Equal(held.Personal!.Version, recovered.Version);
        Assert.True(panel.MirrorRequests > 0);
        Assert.Equal(2, panel.NotModified);
        Assert.Single(panel.Reports);
        panel.Usage = sample => sample;
        var stale = await ReadTrafficAsync(reopened, held, ct).ConfigureAwait(false);
        var retained = ParseUsageEntry(stale);
        Assert.Equal(latest, retained.Usage!.AsOfUtc);
        Assert.True(retained.Usage.Stale);
    }

    [Fact]
    public async Task PersonalUsageCanBeAbsentOnOldServerOrExplicitlyZero()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok);
        var old = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.Null(old.Usage);
        panel.Usage = sample => sample with
        {
            Total = new PersonalTraffic(0, 0),
            Current = new PersonalTraffic(0, 0),
            Profiles = [],
        };
        var refreshed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(refreshed.Ack.Ok);
        var current = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.NotNull(current.Usage);
        Assert.Equal(0UL, current.Usage.Total.Bytes);
        Assert.Empty(current.Usage.Profiles);
        panel.State = "revoked";
        panel.Version++;
        var revoked = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(revoked.Ack.Ok);
        var final = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.Null(final.Usage);
        Assert.Equal(2, panel.UsageRequests);
        var stored = await Stored().ConfigureAwait(false);
        Assert.Empty(stored.Personal!.UsageEnvelope);
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("subscription")]
    [InlineData("device")]
    [InlineData("version")]
    [InlineData("purpose")]
    [InlineData("foreign-profile")]
    [InlineData("negative")]
    [InlineData("unexpected-sum")]
    [InlineData("duplicate-profile")]
    [InlineData("signature")]
    public async Task PersonalUsageRejectsInvalidSnapshotWithoutBlockingProfiles(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var other = Guid.NewGuid();
        panel.Usage = s => change switch
        {
            "issuer" => s with { Issuer = other },
            "subscription" => s with { Subscription = other },
            "device" => s with { Device = other },
            "version" => s with { Version = s.Version + 1 },
            "purpose" => s with { Purpose = "other" },
            "foreign-profile" => s with { Profiles = [s.Profiles[0] with { Id = other }] },
            "negative" => s with { Profiles = [s.Profiles[0] with { Upload = -1 }] },
            "unexpected-sum" => s with { Total = new PersonalTraffic(0, 0) },
            "duplicate-profile" => s with { Profiles = [s.Profiles[1], s.Profiles[1]] },
            _ => s,
        };
        if (change == "signature")
        {
            panel.ChangeUsageSignature = bytes =>
            {
                bytes[^5] = bytes[^5] == 'M' ? (byte)'N' : (byte)'M';
                return bytes;
            };
        }

        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok);
        Assert.Equal(2, first.Added);
        var entry = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.Null(entry.Usage);
        Assert.Single(panel.Reports);
    }

    [Fact]
    public async Task PersonalUsageFinishesDuringWithdrawalWithoutRestoringRevokedCounters()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.NotEmpty(saved.Personal!.UsageEnvelope);
        runtime.Active = "Office";

        panel.Usage = sample => sample with
        {
            AsOfUtc = sample.AsOfUtc?.AddSeconds(1),
            Total = sample.Total with { Upload = GiB + 1 },
        };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.PauseUsage = release;
        panel.ReadingUsage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = TimeSpan.FromSeconds(3);
        deadline.CancelAfter(limit);
        var token = deadline.Token;
        var reading = ReadTrafficAsync(service, saved, token);
        await panel.ReadingUsage.Task.WaitAsync(token).ConfigureAwait(false);
        runtime.Withdrawing = () =>
        {
            Assert.False(reading.IsCompleted);
            release.SetResult();
        };
        panel.State = "revoked";
        panel.Version = 2;
        panel.Awg.Withdrawn = panel.Awg.Generation;
        panel.Xray.Withdrawn = panel.Xray.Generation;
        var refresh = service.RefreshAsync(PersonalSource, token);
        var commands = Task.WhenAll(reading, refresh);
        await commands.WaitAsync(token).ConfigureAwait(false);

        var outcome = await refresh.ConfigureAwait(false);
        Assert.True(outcome.Ack.Ok, outcome.Ack.Message);
        Assert.True(release.Task.IsCompletedSuccessfully);
        Assert.Equal([1L, 2L], panel.Reports);
        Assert.Equal(2, panel.UsageRequests);
        Assert.Null(runtime.Active);
        Assert.Empty(_library.Names);
        var answer = await reading.ConfigureAwait(false);
        Assert.True(answer.Ok, answer.Message);
        var entry = ParseUsageEntry(answer);
        Assert.Equal("revoked", entry.State);
        Assert.Null(entry.Usage);
        var stored = await Stored().ConfigureAwait(false);
        Assert.NotNull(stored.Personal);
        Assert.Equal("revoked", stored.Personal.State);
        Assert.Equal(2, stored.Personal.ReportedVersion);
        Assert.Empty(stored.Personal.UsageEnvelope);
    }

    [Fact]
    public async Task PersonalUsageDoesNotResurrectAnUnboundInstallation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        var saved = await Stored().ConfigureAwait(false);
        panel.PauseUsage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ReadingUsage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = ReadTrafficAsync(service, saved, ct);
        var timeout = TimeSpan.FromSeconds(2);
        await panel.ReadingUsage.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        await _store.RemoveSubscriptionAsync(saved.Name, ct).ConfigureAwait(false);
        panel.PauseUsage.SetResult();
        var ack = await pending.ConfigureAwait(false);
        Assert.True(ack.Ok);
        Assert.Equal("[]", ack.Message);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(subscriptions);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task PersonalUsageClearsOnlyWhenAllApprovedEndpointsDecline(HttpStatusCode status)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample, OfferMirror = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        var saved = await Stored().ConfigureAwait(false);
        panel.OriginRemoved = true;
        var response = await ReadTrafficAsync(service, saved, ct).ConfigureAwait(false);
        var held = ParseUsageEntry(response);
        Assert.NotNull(held.Usage);
        Assert.False(held.Usage.Stale);
        Assert.True(panel.MirrorRequests > 0);
        var unchanged = await Stored().ConfigureAwait(false);
        Assert.Equal(saved.Personal, unchanged.Personal);

        panel.UsageFailure = status;
        var denied = await ReadTrafficAsync(service, saved, ct).ConfigureAwait(false);
        var cleared = ParseUsageEntry(denied);
        Assert.Null(cleared.Usage);
        Assert.Equal(2, cleared.Profiles.Count);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var next = await UsageEntryAsync(reopened, ct).ConfigureAwait(false);
        Assert.Null(next.Usage);
    }

    [Fact]
    public async Task PersonalUsageHonorsCallerCancellationWithoutMarkingTheLastReplyStale()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        var saved = await Stored().ConfigureAwait(false);
        panel.PauseUsage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ReadingUsage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = ReadTrafficAsync(service, saved, cancel.Token);
        var timeout = TimeSpan.FromSeconds(2);
        await panel.ReadingUsage.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        await cancel.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
        var unchanged = await Stored().ConfigureAwait(false);
        Assert.Equal(saved.Personal, unchanged.Personal);
    }

    [Fact]
    public async Task PersonalUsageLeavesExternalXrayCountersAndNetworkUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        var external = Fresh();
        var bytes = System.Text.Encoding.UTF8.GetBytes(Vless);
        _feed.Body = Convert.ToBase64String(bytes);
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var args = new[] { external.Url, "source", "custom" };
        var add = await service.AddAsync(args, ct).ConfigureAwait(false);
        Assert.True(add.Ack.Ok, add.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        var requests = _feed.Requests;
        var response = await ReadTrafficAsync(service, saved, ct).ConfigureAwait(false);
        var rows = JsonSerializer.Deserialize<SubscriptionEntry[]>(response.Message, IpcJson.Options);
        var row = Assert.Single(rows!);
        Assert.Null(row.Personal);
        Assert.Equal(3612439, row.Upload);
        Assert.Equal(94739918, row.Download);
        Assert.Equal(requests, _feed.Requests);
    }

    private static Task<IpcAck> ReadTrafficAsync(
        SubscriptionService service,
        Subscription saved,
        CancellationToken ct)
    {
        var args = new[] { IpcContract.SubscriptionUsage, saved.Name, saved.Offered };
        return service.ListAsync(args, ct);
    }

    private static async Task<PersonalSubscriptionEntry> UsageEntryAsync(
        SubscriptionService service,
        CancellationToken ct)
    {
        var ack = await service.ListAsync(ct).ConfigureAwait(false);
        return ParseUsageEntry(ack);
    }

    private static PersonalSubscriptionEntry ParseUsageEntry(IpcAck ack)
    {
        var rows = JsonSerializer.Deserialize<SubscriptionEntry[]>(ack.Message, IpcJson.Options);
        var row = Assert.Single(rows!);
        Assert.NotNull(row.Personal);
        return row.Personal;
    }
}
#pragma warning restore xUnit1030
