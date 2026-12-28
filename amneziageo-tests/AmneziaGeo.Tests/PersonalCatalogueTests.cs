using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class PersonalCatalogueTests
{
    private const string Source = "house";
    private const string Address = "https://publisher.example/sub/personal/00000000-0000-0000-0000-000000000001";
    private const string Link = Address + "?format=mixed#ag2.hidden";
    private const string Problem = "configuration-update-invalid";
    private const string Name = "local office";
    private const string Fallback = "backup";
    private const string FileText = "[Interface]\nAddress=10.10.0.1/32";
    private static readonly Guid OfficeId = Guid.NewGuid();
    private static readonly Guid BackupId = Guid.NewGuid();

    [Fact]
    public void GroupingKeepsUnrelatedCardsAndWorksBeforeTheFirstDownload()
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var pending = new PersonalSubscriptionEntry("pending", 1, 0, 0, 0, []);
        agent.Data = pending;
        Show(catalogue, 1);
        var group = Assert.Single(catalogue.Groups);
        Assert.True(catalogue.Grouped);
        Assert.False(catalogue.ShowNoConfigsHint);
        Assert.Empty(group.Cards);
        Assert.NotNull(group.Source);
        var text = Loc.Instance.Get("Personal_Pending");
        Assert.Equal(text, group.Source.Summary);

        agent.Data = Data();
        var local = new ConfigEntry(Fallback, "independent.example", false, ConnectionStatus.Disconnected, []);
        var office = Card();
        Show(catalogue, 2, office, local);
        Assert.Equal(2, catalogue.Groups.Count);
        Assert.Same(group, catalogue.Groups[0]);
        var member = Assert.Single(group.Cards);
        Assert.Same(catalogue.Configs[0], member);
        Assert.NotNull(member.PersonalProfile);
        Assert.False(member.ShowLegacyRefresh);
        var unlinked = Assert.Single(catalogue.Groups[1].Cards);
        Assert.Same(catalogue.Configs[1], unlinked);
        Assert.Null(catalogue.Configs[1].PersonalProfile);
        var failed = Assert.Single(group.Uninstalled);
        Assert.Equal(BackupId, failed.Entry.Id);
        Assert.True(failed.Failed);
        var tag = Assert.Single(failed.Tags);
        Assert.True(tag.IsXray);
        var officeTag = Assert.Single(member.ProfileTags);
        Assert.True(officeTag.IsAmneziaWg);

        agent.Data = Data("applied", true);
        var backup = Card(Fallback);
        Show(catalogue, 3, office, backup);
        Assert.Single(catalogue.Groups);
        Assert.Empty(group.Uninstalled);
        Assert.Same(failed, group.Cards[1].PersonalProfile);
        Assert.False(failed.Attention);
        Assert.False(failed.HasAction);
    }

    [Fact]
    public async Task HistorySurvivesUpdatesAndStaysSeparateFromProfileText()
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var card = Card();
        Show(catalogue, 1, card);
        var source = Assert.Single(catalogue.Subscriptions);
        catalogue.OpenHistoryCommand.Execute(source);
        Assert.True(catalogue.ShowHistory);
        Assert.False(catalogue.IsSectionCatalogue);
        Assert.Equal(Address, source.Address);
        Assert.DoesNotContain("hidden", source.Address);
        Assert.NotEmpty(source.LastSuccess);
        Assert.NotEmpty(source.AppliedWhen);
        Assert.Single(source.Changes);
        var newer = new PersonalHistoryEntry(1234567893, 5, "applied", "", "");
        var previous = agent.Data.History;
        agent.Data = agent.Data with { Version = 5, History = [newer, .. previous] };
        Show(catalogue, 2, card);
        Assert.Same(source, catalogue.History);
        Assert.Equal(2, source.Changes.Count);
        Assert.Contains("5", source.Versions);
        var back = catalogue.TryNavigateBack();
        Assert.True(back);
        Assert.True(catalogue.IsSectionCatalogue);
        catalogue.OpenConfigFor(Name);
        await catalogue.OpenConfigSourceCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(FileText, catalogue.ConfigExport?.ConfText);
        Assert.NotEqual(source.Address, catalogue.ConfigExport?.ConfText);
        Assert.False(catalogue.ConfigExport?.CanExportSubscription);
        catalogue.EnterSection();
        catalogue.OpenHistoryCommand.Execute(source);
        agent.HasSource = false;
        Show(catalogue, 3);
        Assert.Null(catalogue.History);
        Assert.False(catalogue.Grouped);
        Assert.True(catalogue.ShowNoConfigsHint);
    }

    [Fact]
    public async Task RetryAddressesOnlyTheSelectedIdAndRejectsLateClicks()
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var card = Card();
        Show(catalogue, 1, card);
        var source = Assert.Single(catalogue.Subscriptions);
        var profile = Assert.Single(catalogue.Groups[0].Uninstalled);
        var wait = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        agent.CommandResult = wait;
        var retry = profile.RunCommand.ExecuteAsync(null);
        Assert.True(profile.Busy);
        await profile.RunCommand.ExecuteAsync(null).ConfigureAwait(false);
        var action = Assert.Single(agent.Actions);
        Assert.Equal(IpcContract.OpRetrySubscriptionProfile, action.Op);
        var id = BackupId.ToString("D");
        Assert.Equal([Source, id], action.Args);
        var data = Data("applied", true);
        agent.Data = data;
        var ack = new IpcAck(true, string.Empty);
        wait.SetResult(ack);
        await retry.ConfigureAwait(false);
        Assert.False(profile.Busy);
        Assert.False(source.Busy);
        Assert.False(profile.HasAction);
        await profile.RunCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Single(agent.Actions);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    public async Task OnlyTheRunningProfileWithAnIncompatibleChangeOffersReconnect(
        bool active,
        bool coordination,
        bool expected)
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var update = new ConfigurationUpdate("revision", "baseline", ["port"]) { RequiresCoordination = coordination };
        var card = Card(Name, active, update);
        Show(catalogue, 1, card);
        var profile = catalogue.Configs[0].PersonalProfile;
        Assert.NotNull(profile);
        Assert.Equal(expected, profile.Reconnect);
        Assert.True(profile.HasAction);
        await profile.RunCommand.ExecuteAsync(null).ConfigureAwait(false);
        var command = Assert.Single(agent.Actions);
        Assert.Equal(IpcContract.OpApplyConfigUpdate, command.Op);
        Assert.Equal([Name, "revision", "baseline"], command.Args);
        Assert.False(profile.HasAction);
        Assert.False(profile.Busy);
    }

    [Fact]
    public async Task UpdatesKeepUnsavedNameTextAndTransportAndDoNotReconnect()
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var update = new ConfigurationUpdate("revision", "baseline", ["port"]) { RequiresCoordination = true };
        var card = Card(Name, true, update);
        Show(catalogue, 1, card);
        catalogue.OpenConfigFor(Name);
        var editor = catalogue.ConfigTransport;
        var text = catalogue.ConfigExport;
        Assert.NotNull(editor);
        Assert.NotNull(text);
        editor.MtuMode = (int)MtuMode.Custom;
        editor.Mtu = "1350";
        catalogue.ConfigRename = "my name";
        text.ConfText = "draft";
        var profile = catalogue.OpenPersonalProfile;
        Assert.NotNull(profile);
        agent.Text = "new server version";
        agent.Data = agent.Data with { AppliedVersion = 4 };
        var changed = card with { Endpoint = "new.example:443" };
        Show(catalogue, 2, changed);
        await profile.RunCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Empty(agent.Actions);
        Assert.True(catalogue.HasUnsavedChanges);
        Assert.Equal("my name", catalogue.ConfigRename);
        Assert.Same(editor, catalogue.ConfigTransport);
        Assert.Equal("1350", editor.Mtu);
        Assert.Equal("draft", text.ConfText);
        Assert.False(catalogue.CanApplyOpenConfigurationUpdate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ImportShowsTheCatalogueOnlyAfterTheSubscriptionWasStored(bool saved)
    {
        using var agent = new Panel();
        agent.HasSource = false;
        var catalogue = Create(agent);
        Show(catalogue, 1);
        catalogue.BeginImportDraft();
        catalogue.SectionConfigName = "installation";
        catalogue.SectionConfigText = Link;
        Show(catalogue, 2);
        Assert.Equal(Link, catalogue.SectionConfigText);
        var result = new IpcAck(false, Problem) { SubscriptionSaved = saved };
        agent.CommandResult = new TaskCompletionSource<IpcAck>();
        agent.CommandResult.SetResult(result);
        agent.HasSource = saved;
        await catalogue.SaveSectionCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(saved, catalogue.Grouped);
        Assert.Equal(!saved, catalogue.IsCreatingSectionConfig);
        var draft = saved ? "" : Link;
        Assert.Equal(draft, catalogue.SectionConfigText);
        if (saved)
        {
            Assert.True(catalogue.IsSectionCatalogue);
            Assert.Contains(catalogue.Groups[0].Uninstalled, row => row.Failed && row.HasAction);
        }
    }

    [Fact]
    public void MovingInsideAGroupDoesNotChangeTheSlotsOfOtherSubscriptions()
    {
        using var agent = new Panel();
        agent.Data = Data("applied", true);
        var catalogue = Create(agent);
        var office = Card();
        var backup = Card(Fallback);
        var other = new ConfigEntry("external", "other.example", false, ConnectionStatus.Disconnected, []);
        Show(catalogue, 1, office, other, backup);
        catalogue.FollowActiveCard(Name);
        var position = catalogue.MovePicked(1);
        Assert.Equal(1, position);
        var action = Assert.Single(agent.Actions);
        Assert.Equal(IpcContract.OpReorderConfigs, action.Op);
        Assert.Equal([Fallback, "external", Name], action.Args);
        Show(catalogue, 2, office, other, backup);
        Assert.Equal(Fallback, catalogue.Groups[0].Cards[0].Name);
        Show(catalogue, 3, backup, other, office);
        Assert.Equal(Fallback, catalogue.Groups[0].Cards[0].Name);
    }

    [Fact]
    public void DetailsRefreshUsageWithoutReplacingTheActiveProfileOrHistory()
    {
        using var agent = new Panel();
        var catalogue = Create(agent);
        var card = Card();
        Show(catalogue, 1, card);
        var source = Assert.Single(catalogue.Subscriptions);
        var profile = source.Profiles[0];
        var history = source.Changes;
        Assert.False(source.HasUsage);
        var total = new PersonalTraffic(6144, 0);
        var current = new PersonalTraffic(1024, 0);
        var rows = new Dictionary<Guid, PersonalTraffic> { [OfficeId] = current };
        var usage = new PersonalUsageEntry(null, true, false, total, current, rows);
        agent.Data = agent.Data with { Usage = usage };
        catalogue.OpenHistoryCommand.Execute(source);
        Assert.Same(source, catalogue.History);
        Assert.Same(profile, source.Profiles[0]);
        Assert.Same(history, source.Changes);
        var query = Assert.Single(agent.UsageRequests);
        Assert.Equal([IpcContract.SubscriptionUsage, Source, source.Offered], query);
        Assert.True(source.HasUsage);
        var traffic = source.Traffic;
        Assert.Equal(4, traffic.Count);
        Assert.Equal(Name, traffic[2].Name);
        Assert.Equal("—", traffic[3].Volume);
        Show(catalogue, 2, card);
        Assert.Same(traffic, source.Traffic);
        agent.Data = agent.Data with { Usage = null };
        Show(catalogue, 3, card);
        Assert.Same(source, catalogue.History);
        Assert.False(source.HasUsage);
        Assert.Empty(source.Traffic);
        Assert.Same(profile, source.Profiles[0]);
        agent.HasSource = false;
        Show(catalogue, 4);
        Assert.Null(catalogue.History);
    }

    private static ConfigViewModel Create(Panel panel)
    {
        var preferences = new UiPreferences(false);
        var host = new MainWindowViewModel(panel, preferences);
        return host.Config;
    }

    private static void Show(ConfigViewModel catalogue, int stamp, params ConfigEntry[] cards)
    {
        var snapshot = new StatusSnapshot("1", null, cards) { SubscriptionStamp = stamp };
        catalogue.Apply(snapshot);
    }

    private static ConfigEntry Card(
        string name = Name,
        bool active = false,
        ConfigurationUpdate? update = null)
    {
        var status = active ? ConnectionStatus.Connected : ConnectionStatus.Disconnected;
        var xray = name == Fallback;
        return new ConfigEntry(name, "unit.example:443", false, status, [], Subscription: Source, Update: update, IsXray: xray);
    }

    private static PersonalSubscriptionEntry Data(string state = "failed", bool installed = false)
    {
        var one = new PersonalProfileEntry(OfficeId, Name, "awg", "staged", 1, "") { ConfigName = Name };
        var error = state == "failed" ? Problem : string.Empty;
        var two = new PersonalProfileEntry(BackupId, Fallback, "xray", state, 2, error)
        {
            ConfigName = installed ? Fallback : "",
        };
        var history = new PersonalHistoryEntry(1234567890, 4, "failed", Fallback, "xray");
        return new PersonalSubscriptionEntry("allowed", 4, 3, 3, 1234567880, [one, two])
        {
            History = [history],
            LastSuccessAt = 1234567880,
        };
    }

    private sealed class Panel : IAgentConnection
    {
        public PersonalSubscriptionEntry Data { get; set; } = PersonalCatalogueTests.Data();
        public bool HasSource { get; set; } = true;
        public List<IpcCommand> Actions { get; } = [];
        public List<IReadOnlyList<string>> UsageRequests { get; } = [];
        public string Text { get; set; } = FileText;
        public TaskCompletionSource<IpcAck>? CommandResult { get; set; }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            if (command.Op == IpcContract.OpListSubscriptions)
            {
                if (command.Args.Count > 0)
                {
                    UsageRequests.Add(command.Args);
                }

                var source = new SubscriptionEntry(Source, Link, "Home", 0, 0, 0, 0, 0, 0, "", 1, 0) { Personal = Data };
                var entries = HasSource ? new[] { source } : [];
                var json = JsonSerializer.Serialize(entries, IpcJson.Options);
                return Response(json);
            }

            if (command.Op == IpcContract.OpGetConfig)
            {
                return Response(Text);
            }

            if (command.Op is IpcContract.OpRetrySubscriptionProfile or IpcContract.OpApplyConfigUpdate
                or IpcContract.OpReorderConfigs or IpcContract.OpAddSubscription)
            {
                Actions.Add(command);
                if (CommandResult is not null)
                {
                    return CommandResult.Task;
                }
            }

            return Response(string.Empty);
        }

        private static Task<IpcAck> Response(string text)
        {
            var ack = new IpcAck(true, text);
            return Task.FromResult(ack);
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);
        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }
    }
}
