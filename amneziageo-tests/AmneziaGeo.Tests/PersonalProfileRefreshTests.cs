using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private sealed class RunningLibrary : ISubscriptionLibrary, IPersonalRuntime, IPersonalPriorities
    {
        private readonly MemoryLibrary _catalog;

        /// <summary>
        /// ctor
        /// </summary>
        internal RunningLibrary(MemoryLibrary catalog)
        {
            _catalog = catalog;
        }

        public bool InterruptAdd { get; set; }
        public string? Active { get; set; }
        public Action? Withdrawing { get; set; }
        public List<string> Candidates { get; } = [];
        public List<(string Name, int? Priority)> Recommendations { get; } = [];
        public bool IsRunning(string name) => Active == name;

        public async Task WithdrawAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<string> names,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            Withdrawing?.Invoke();
            foreach (var name in names)
            {
                await _catalog.DropAsync(name, ct).ConfigureAwait(false);
            }

            var allowed = backups.Where(entry => entry.Priority.HasValue).Select(entry => entry.Name).ToArray();
            Candidates.AddRange(allowed);
            if (Active is not null && names.Contains(Active))
            {
                Active = allowed.FirstOrDefault();
            }
        }

        public Task RecommendAsync(IReadOnlyList<(string Name, int? Priority)> profiles, CancellationToken ct)
        {
            Recommendations.Clear();
            Recommendations.AddRange(profiles);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct) => _catalog.NamesAsync(ct);
        public Task<string?> TextAsync(string name, CancellationToken ct) => _catalog.TextAsync(name, ct);
        public async Task AddAsync(string name, string text, CancellationToken ct)
        {
            await _catalog.AddAsync(name, text, ct).ConfigureAwait(false);
            if (InterruptAdd)
            {
                InterruptAdd = false;
                throw new IOException("lost-write-receipt");
            }
        }

        public Task EditAsync(string name, string text, CancellationToken ct) => _catalog.EditAsync(name, text, ct);
        public Task DropAsync(string name, CancellationToken ct) => throw new InvalidOperationException();
        public Task RemoveAsync(string name, CancellationToken ct) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task PersonalExistingDeviceAddsTwoReservesAndChangesPrimaryWithoutReimport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Present = false;
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Equal(1, first.Added);
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var main = panel.Awg.Name;
        var second = panel.Xray.Name;
        var config = Config("South", "south.example:51822", "10.0.2.2/32");
        var link = Link(config);
        var server = Guid.NewGuid();
        var third = new PersonalNode { Server = server, Name = "South", Protocol = "awg", File = link, Priority = 1 };
        fleet.SetOrder([main]);
        fleet.Add(main);
        panel.Xray.Present = true;
        panel.Xray.Priority = 2;
        panel.Additional.Add(third);
        panel.Version++;
        var added = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(added.Ack.Ok, added.Ack.Message);
        Assert.Equal(2, added.Added);
        var slots = await PersonalPriorities.ResolveAsync(_store, runtime.Recommendations, ct).ConfigureAwait(false);
        fleet.Recommend(slots);
        Assert.Equal([main, third.Name, second], fleet.Order);
        Assert.Equal([main], fleet.Wanted);
        fleet.Add(second);
        fleet.Add(third.Name);
        panel.Xray.Priority = 0;
        panel.Awg.Priority = 2;
        panel.Version++;
        var promoted = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(promoted.Ack.Ok, promoted.Ack.Message);
        Assert.Empty(promoted.Rewritten);
        Assert.Empty(promoted.Reconnect);
        slots = await PersonalPriorities.ResolveAsync(_store, runtime.Recommendations, ct).ConfigureAwait(false);
        fleet.Recommend(slots);
        Assert.Equal([second, third.Name, main], fleet.Order);
        Assert.Equal(second, fleet.Carrier);
        var stored = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var source = Assert.Single(stored);
        Assert.Equal(panel.Device, source.Personal?.Device);
        Assert.Equal(panel.Invitation, source.Personal?.Invitation);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Equal(1, third.Requests);
    }

    [Fact]
    public async Task PersonalInterruptedAddRecoversItsCardAndDoesNotDuplicateTheFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library) { InterruptAdd = true };
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.False(first.Ack.Ok);
        Assert.Empty(panel.Reports);
        Assert.Equal(2, _library.Names.Count);
        var restarted = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var retry = await restarted.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(2, _library.Names.Count);
        Assert.Equal(1, panel.Awg.Requests);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.Equal(2, members.Count);
        Assert.All(members, member => Assert.True(member.Present));
        Assert.Single(panel.Reports);
    }

    [Fact]
    public async Task PersonalWithdrawalKeepsUnrelatedCredentialsWithThePreviousName()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var independent = Config("separate-server");
        await _library.EditAsync("Office", independent, ct).ConfigureAwait(false);
        panel.Awg.Present = false;
        panel.Awg.Withdrawn = 1;
        panel.Version++;
        var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        var current = _library.Text("Office");
        Assert.Equal(independent, current);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        var remaining = Assert.Single(members);
        Assert.Equal("North", remaining.ConfigName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalWithdrawalSwitchesToAllowedBackupAndDoesNotReviveRetiredGeneration(bool awgFirst)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var first = awgFirst ? panel.Awg : panel.Xray;
        var second = awgFirst ? panel.Xray : panel.Awg;
        first.Priority = 0;
        second.Priority = 1;
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        Assert.Equal(first.Name, runtime.Recommendations[0].Name);
        var before = _library.Text(first.Name);
        const string custom = "local-name";
        await _library.AddAsync(custom, before, ct).ConfigureAwait(false);
        await _library.RemoveAsync(first.Name, ct).ConfigureAwait(false);
        await _store.RenameSubscriptionMemberAsync(first.Name, custom, ct).ConfigureAwait(false);
        var transport = new ConfigTransport(custom, true, WebSocketHost: "my.proxy.example", WebSocketPort: 7443);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var key = ConfigRouting.SelectionKey(custom);
        await _store.SetSettingAsync(key, "42", ct).ConfigureAwait(false);
        runtime.Active = custom;

        first.Withdrawn = 1;
        first.Generation = 2;
        first.Pending = true;
        panel.Version++;
        var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        var revoked = Assert.Single(result.Dropped);
        Assert.Equal(custom, revoked);
        Assert.Equal(second.Name, runtime.Active);
        var backup = Assert.Single(runtime.Candidates);
        Assert.Equal(second.Name, backup);
        Assert.DoesNotContain(custom, _library.Names);
        Assert.Single(panel.Reports);

        panel.Version++;
        first.Withdrawn = null;
        first.Generation = 1;
        first.Pending = false;
        var replay = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(replay.Ack.Ok);
        Assert.DoesNotContain(custom, _library.Names);
        Assert.Equal(1, first.Requests);

        first.Withdrawn = 1;
        first.Generation = 2;
        first.Name = "changed";
        panel.Version++;
        var restored = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(restored.Ack.Ok, restored.Ack.Message);
        Assert.Equal(2, _library.Names.Count);
        Assert.Equal(2, first.Requests);
        Assert.Contains(custom, _library.Names);
        Assert.Equal(second.Name, runtime.Active);
        var list = await _store.GetSettingAsync(key, ct).ConfigureAwait(false);
        var settings = await _store.GetConfigTransportAsync(custom, ct).ConfigureAwait(false);
        Assert.Equal("42", list);
        Assert.Equal(transport.WebSocketHost, settings?.WebSocketHost);
        Assert.Equal(transport.WebSocketPort, settings?.WebSocketPort);
        var reports = new[] { 1L, 4L };
        Assert.Equal(reports, panel.Reports);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalCompatibleChangeUpdatesFileWithoutRestartingRunningTunnel(bool preview)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        runtime.Active = "Office";
        var config = Config("Office");
        var revised = config.Replace("PersistentKeepalive = 25", "PersistentKeepalive = 30", StringComparison.Ordinal);
        panel.Awg.File = Link(revised);
        panel.Version++;

        var actions = Array.Empty<string>();
        if (preview)
        {
            var check = await service.CheckForConfigAsync("Office", ct).ConfigureAwait(false);
            Assert.True(check.Ack.Ok, check.Ack.Message);
            Assert.Empty(check.Rewritten);
            var pending = await ConfigurationUpdates.ReadAsync(_store, "Office", ct).ConfigureAwait(false);
            Assert.NotNull(pending);
            Assert.False(pending.RequiresCoordination);
            actions = ["Office", pending.Revision, pending.BaseRevision];
        }

        var update = preview
            ? await service.ApplyAsync(actions, ct).ConfigureAwait(false)
            : await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        var edited = Assert.Single(update.Rewritten);
        Assert.Equal("Office", edited);
        Assert.Empty(update.Reconnect);
        var saved = _library.Text("Office");
        Assert.Contains("PersistentKeepalive = 30", saved);
        var draft = await ConfigurationUpdates.ReadAsync(_store, "Office", ct).ConfigureAwait(false);
        Assert.Null(draft);
        var reports = new[] { 1L, 2L };
        Assert.Equal(reports, panel.Reports);
    }

    [Fact]
    public async Task PersonalRunningProfileStagesReplacementAndAppliesExactRevisionAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var runtime = new RunningLibrary(_library);
        var service = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        runtime.Active = "North";
        panel.Xray.File = Alternate;
        panel.Version++;
        var step = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(step.Ack.Ok, step.Ack.Message);
        Assert.Empty(step.Rewritten);
        var current = _library.Text("North");
        Assert.Equal(Vless, current);
        Assert.Single(panel.Reports);
        var update = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.NotNull(update);
        Assert.True(update.RequiresCoordination);
        await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var reopened = new SubscriptionService(http, _store, runtime) { XrayImportEnabled = true };
        var actions = new[] { "North", update.Revision, update.BaseRevision };
        var apply = await reopened.ApplyAsync(actions, ct).ConfigureAwait(false);
        Assert.True(apply.Ack.Ok, apply.Ack.Message);
        var edited = Assert.Single(apply.Rewritten);
        Assert.Equal("North", edited);
        var reconnect = Assert.Single(apply.Reconnect);
        Assert.Equal(edited, reconnect);
        var final = _library.Text("North");
        Assert.Equal(Alternate, final);
        Assert.Equal(2, panel.Xray.Requests);
        var reports = new[] { 1L, 2L };
        Assert.Equal(reports, panel.Reports);
    }

    [Fact]
    public async Task PersonalWriteFailureDoesNotRollBackRevocationOrOtherProgress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        _library.FailNextEdit = "North";
        panel.Awg.Present = false;
        panel.Awg.Withdrawn = 1;
        panel.Xray.File = Alternate;
        panel.Version++;
        var failure = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(failure.Ack.Ok);
        Assert.DoesNotContain("Office", _library.Names);
        var current = _library.Text("North");
        Assert.Equal(Vless, current);
        Assert.Single(panel.Reports);
        var retry = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Single(_library.Dropped);
        var next = _library.Text("North");
        Assert.Equal(Alternate, next);
        Assert.Equal(2, panel.Reports.Count);
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("revoked")]
    public async Task PersonalDeviceWithdrawalClearsAllProfilesAndPendingUpdates(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var start = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(start.Ack.Ok, start.Ack.Message);
        panel.State = "unpublished";
        panel.Version++;
        var paused = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(paused.Ack.Ok, paused.Ack.Message);
        Assert.Equal(2, _library.Names.Count);
        Assert.Single(panel.Reports);
        panel.State = state;
        panel.Version++;
        var blocked = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(blocked.Ack.Ok, blocked.Ack.Message);
        Assert.Equal(2, blocked.Gone);
        Assert.Empty(_library.Names);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.All(members, member => Assert.False(member.Present));
        Assert.All(members, member => Assert.Empty(member.Variants));
        var reports = new[] { 1L, 3L };
        Assert.Equal(reports, panel.Reports);
    }
}
#pragma warning restore xUnit1030
