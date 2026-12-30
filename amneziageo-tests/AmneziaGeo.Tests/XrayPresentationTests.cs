using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class XrayPresentationTests
{
    private const string Link = "vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443"
        + "?type=tcp&security=reality&flow=xtls-rprx-vision&sni=front%2Eexample&fp=chrome&pbk=hidden#Test";

    [Fact]
    public void DetailsOnlyContainPublicFields()
    {
        var details = XrayDetails.Read(Link);
        var expected = new XrayDetails("VLESS", "node.example", 443, "TCP", "REALITY", "xtls-rprx-vision", "front.example", "chrome");
        Assert.Equal(expected, details);
        var plain = Link.Replace("security=reality", "security=none", StringComparison.Ordinal);
        var other = XrayDetails.Read(plain);
        Assert.NotNull(other);
        Assert.Empty(other.Sni);
        Assert.Empty(other.Fingerprint);
    }

    [Fact]
    public void DraftDropsDetailsWhenTheSourceChanges()
    {
        using var agent = new Stub();
        var prefs = new UiPreferences();
        var host = new MainWindowViewModel(agent, prefs);
        var config = new ConfigViewModel(host, agent);
        var entries = Array.Empty<ConfigEntry>();
        config.Apply(entries);
        config.BeginImportDraft();
        var applied = config.ApplyImportText(Link);
        Assert.True(applied);
        Assert.NotNull(config.DraftDetails);
        Assert.True(config.ShowXrayImportNotice);
        Assert.False(config.CanSaveSectionConfig);
        Assert.False(config.ShowSectionTransport);
        config.SectionConfigText = "https://sub.example/demo";
        Assert.False(config.ShowXrayImportNotice);
        Assert.True(config.CanSaveSectionConfig);
        Assert.Null(config.DraftDetails);
        Assert.False(config.ShowSectionTransport);
    }

    [Fact]
    public void LinkRetainsOriginalPayloadWhenSwitchingQrModes()
    {
        using var agent = new Stub();
        var export = new ExportDialogViewModel(agent, "example");
        export.Seed(Link);
        Assert.False(export.CanExportConf);
        Assert.True(export.IsQrLink);
        Assert.Equal(Link, export.Payload);
        export.SubscriptionUrl = "https://sub.example/test";
        export.ModeIndex = 2;
        Assert.Equal(export.SubscriptionUrl, export.Payload);
        export.ModeIndex = 0;
        Assert.True(export.IsQrLink);
        Assert.Equal(Link, export.Payload);
        export.ConfText = "[Interface]\n[Peer]";
        var invalid = export.CanCommit();
        Assert.False(invalid);
        export.Revert();
        var valid = export.CanCommit();
        Assert.True(valid);
    }

    [Fact]
    public void OpeningSourceReadsTheLatestConfigWithoutReadingTheSubscription()
    {
        const string profile = "example";
        const string subscription = "https://sub.example/test";
        using var agent = new Stub { ConfigText = Link, SubscriptionUrl = subscription };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var config = host.Config;
        var entry = new ConfigEntry(profile, "node.example:443", false, ConnectionStatus.Disconnected, [],
            Subscription: "source", IsXray: true);
        config.Apply([entry]);
        config.OpenConfig = profile;

        Assert.Equal(0, agent.SubscriptionReads);
        var current = Link.Replace("node.example", "new.example", StringComparison.Ordinal);
        agent.ConfigText = current;
        config.OpenConfigSourceCommand.Execute(null);

        Assert.True(config.IsSectionSource);
        var export = Assert.IsType<ExportDialogViewModel>(config.ConfigExport);
        Assert.Equal(current, export.ConfText);
        Assert.Equal(0, agent.SubscriptionReads);
    }

    [Fact]
    public void ReopeningXrayExportShowsTheProfileBeforeTheSubscription()
    {
        const string profile = "example";
        const string subscription = "https://sub.example/test";
        using var agent = new Stub { ConfigText = Link, SubscriptionUrl = subscription };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var config = host.Config;
        var entry = new ConfigEntry(profile, "node.example:443", false, ConnectionStatus.Disconnected, [],
            Subscription: "source", IsXray: true);
        config.Apply([entry]);
        config.OpenConfig = profile;

        config.SelectConfigSectionCommand.Execute("export");
        var export = Assert.IsType<ExportDialogViewModel>(config.ConfigExport);
        Assert.Equal(subscription, export.SubscriptionUrl);
        export.ModeIndex = 2;
        Assert.Equal(subscription, export.Payload);

        Assert.True(config.TryNavigateBack());
        config.SelectConfigSectionCommand.Execute("export");

        Assert.True(export.IsQrLink);
        Assert.Equal(Link, export.Payload);
    }

    [Fact]
    public void OnlyTheSupportedEngineCanConnect()
    {
        var row = new ConfigItemViewModel { IsXray = true };
        Assert.False(row.Profile.CanConnect);
        var xray = Assert.Single(row.ProfileTags);
        Assert.Empty(row.Tags);
        Assert.Equal("Xray", xray.Text);
        Assert.True(xray.IsXray);
        Assert.False(xray.Interactive);
        row.IsXray = false;
        Assert.True(row.Profile.CanConnect);
        Assert.True(row.Profile.SupportsTransportProxy);
        var wg = Assert.Single(row.ProfileTags);
        Assert.True(wg.IsAmneziaWg);
        Assert.DoesNotContain(row.Tags, tag => tag.IsAmneziaWg || tag.IsXray);
        Assert.Equal("AmneziaWG", wg.Text);
        Assert.False(wg.Interactive);
    }

    [Fact]
    public async Task ASecondSubscriptionOnTheSameHostGetsAUniqueName()
    {
        using var agent = new Stub();
        var prefs = new UiPreferences();
        var host = new MainWindowViewModel(agent, prefs);
        var config = new ConfigViewModel(host, agent);
        var imported = new ConfigEntry("existing", "node.example:443", false, ConnectionStatus.Disconnected, [],
            Subscription: "sub.example", IsXray: true);
        config.Apply([imported]);
        config.BeginImportDraft();
        var applied = config.ApplyImportText("https://sub.example/new");
        Assert.True(applied);
        Assert.Equal("sub.example (2)", config.SectionConfigName);
        await config.SaveSectionCommand.ExecuteAsync(null);
        Assert.Equal(["https://sub.example/new", "sub.example (2)"], agent.Added);
    }

    [Fact]
    public async Task DeferredSubscriptionShowsNoticeUntilItsAddressChanges()
    {
        var message = IpcMessage.Key(XrayLinkCodec.ImportUnavailableMessageKey);
        using var agent = new Stub { AddSubscriptionReply = new IpcAck(false, message) };
        var prefs = new UiPreferences();
        var host = new MainWindowViewModel(agent, prefs);
        var config = host.Config;
        config.Apply(Array.Empty<ConfigEntry>());
        config.BeginImportDraft();
        config.ApplyImportText("https://sub.example/demo");

        await config.SaveSectionCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.True(config.IsSectionImport);
        Assert.True(config.ShowXrayImportNotice);
        Assert.False(config.ShowSubscriptionImportHint);
        Assert.False(config.CanSaveSectionConfig);
        Assert.Empty(config.SectionConfigStatus);
        config.SectionConfigName = "another name";
        Assert.True(config.ShowXrayImportNotice);
        config.SectionConfigText = "https://sub.example/other";
        Assert.False(config.ShowXrayImportNotice);
        Assert.True(config.ShowSubscriptionImportHint);
        Assert.True(config.CanSaveSectionConfig);
    }

    private sealed class Stub : IAgentConnection
    {
        public IReadOnlyList<string> Added { get; private set; } = [];

        public IpcAck AddSubscriptionReply { get; init; } = new(true, string.Empty);

        public string ConfigText { get; set; } = string.Empty;

        public string SubscriptionUrl { get; init; } = string.Empty;

        public int SubscriptionReads { get; private set; }

        public event Action? Connected
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        public void Start() { }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            if (command.Op == IpcContract.OpAddSubscription)
            {
                Added = command.Args;
                return Task.FromResult(AddSubscriptionReply);
            }

            if (command.Op == IpcContract.OpConfigSubscription)
            {
                SubscriptionReads++;
                var subscription = new IpcAck(true, SubscriptionUrl);
                return Task.FromResult(subscription);
            }

            var text = command.Op == IpcContract.OpGetConfig ? ConfigText : string.Empty;
            var reply = new IpcAck(true, text);
            return Task.FromResult(reply);
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose() { }
    }
}
