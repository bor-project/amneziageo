using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class TransportProxyUiTests
{
    private static readonly ProxyReference First = new("a5b67339-b508-4c20-a3c0-6457ea303f59", "proxy1");
    private static readonly ProxyReference Second = new("b517f53a-2a57-47e6-b00e-19706ee38f9a", "proxy1");

    [Fact]
    public async Task HomeAndConfigurationToggleOnlyTheSelectedProxy()
    {
        var summary = Summary(First) with { CompatibleConfigs = ["vpn"] };
        var agent = new Agent { Summaries = [summary] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var vpn = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            TransportProxy: First, TransportProxyChosen: true, TransportProxyEnabled: false);
        var other = vpn with { Name = "other", TransportProxy = null };
        var snapshot = new StatusSnapshot("1", null, [vpn, other], Active: false, SelectedTarget: vpn.Name, TransportProxies: [summary]);
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
        var config = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        var card = Assert.Single(host.Config.Configs, item => item.Name == vpn.Name);
        Assert.Same(card, config);
        Assert.Equal("WebSocket · cdn.example:443", config.HomeProxyLabel);
        Assert.False(config.ProxyEnabled);
        Assert.True(config.CanToggleProxy);

        await config.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        Assert.True(card.ProxyEnabled);
        Assert.Contains(agent.Commands, command => command.Op == IpcContract.OpSelectTransportProxy
            && command.Args[0] == vpn.Name && command.Args[2] == "on");

        var switched = snapshot with { SelectedTarget = other.Name };
        host.Home.Apply(switched);
        var next = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        var none = Loc.Instance.Get("Proxies_None");
        Assert.Equal(none, next.HomeProxyLabel);
        Assert.False(next.ProxyEnabled);
        Assert.False(next.CanToggleProxy);

        host.Home.Apply(snapshot);
        Assert.Same(config, host.Home.ActiveConfig);
        await card.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        Assert.False(config.ProxyEnabled);
        Assert.Equal(First, config.SelectedProxyReference);
        Assert.Contains(agent.Commands, command => command.Op == IpcContract.OpSelectTransportProxy
            && command.Args[0] == vpn.Name && command.Args[2] == "off");
        Assert.DoesNotContain(agent.Commands, command => command.Op == IpcContract.OpSelectTransportProxy
            && command.Args[0] == other.Name);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void HomeVisibilityPersistsWithoutChangingRoutingOrProxy(
        bool showRouting,
        bool showProxy)
    {
        var folder = Path.GetRandomFileName();
        var directory = Path.Combine(TestStorage.Root, folder);
        var preferences = new UiPreferences(true, directory)
        {
            ShowHomeRouting = !showRouting,
            ShowHomeProxy = !showProxy,
        };
        using var agent = new Agent();
        var host = new MainWindowViewModel(agent, preferences);
        var plan = new ProxyFailoverPlan(true, true, [First, Second], [], []);
        var vpn = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Connected, [],
            TransportProxy: First, TransportProxyPlan: plan);
        var list = new RoutingListEntry(7, "office", 0, 0, 0);
        var snapshot = new StatusSnapshot("1", vpn.Name, [vpn], [list], BoundStatus: vpn.Status,
            SelectedTarget: vpn.Name, SelectedRoutingList: list.Id, ServerListsOf: vpn.Name, ServerLists: [list.Id]);
        host.Config.Apply(snapshot);
        host.Routing.Apply(snapshot);
        host.Home.Apply(snapshot);
        agent.Commands.Clear();

        host.General.ShowHomeRouting = showRouting;
        Assert.NotEqual(showProxy, host.General.ShowHomeProxy);
        host.General.ShowHomeProxy = showProxy;

        Assert.Empty(agent.Commands);
        Assert.True(host.Routing.HomeRoutingOn);
        Assert.True(host.Routing.HomeRoutingLocked);
        Assert.Equal(list.Name, host.Routing.HomeRoutingList);
        var active = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        Assert.True(active.ProxyEnabled);
        Assert.Equal(First, active.SelectedProxyReference);
        var loaded = UiPreferences.Load(directory);
        var reopened = new GeneralViewModel(agent, loaded);
        Assert.Equal(showRouting, reopened.ShowHomeRouting);
        Assert.Equal(showProxy, reopened.ShowHomeProxy);
    }

    [Fact]
    public void HomeProxyIsOnlyAvailableForAmneziaWg()
    {
        var agent = new Agent();
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var vpn = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            TransportProxy: First, TransportProxyEnabled: true);
        var xray = vpn with { Name = "xray", Endpoint = "xray.example:443", IsXray = true };
        var snapshot = new StatusSnapshot("1", null, [vpn, xray], Active: false, SelectedTarget: xray.Name) { SupportsXray = true };
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);

        var active = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        Assert.True(active.IsXray);
        Assert.False(active.Profile.SupportsTransportProxy);
        Assert.False(active.ToggleProxyCommand.CanExecute(null));
        host.OpenHomeProxyCommand.Execute(null);
        Assert.True(host.IsHome);

        var switched = snapshot with { SelectedTarget = vpn.Name };
        host.Home.Apply(switched);

        var next = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        Assert.True(next.Profile.SupportsTransportProxy);
        Assert.True(next.ToggleProxyCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    public async Task ProxyCatalogueReturnsToItsEntryPoint(
        bool compact,
        bool fromHome,
        bool enabled)
    {
        var firstProxy = Summary(First) with { CompatibleConfigs = ["vpn"], Targets = new(true, [new("vpn.example", 51820)]) };
        var secondProxy = Summary(Second) with { CompatibleConfigs = ["other"], Targets = new(true, [new("other.example", 51821)]) };
        var agent = new Agent { Summaries = [firstProxy, secondProxy] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences) { WindowWidth = compact ? 390 : 1120 };
        var vpn = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            TransportProxy: First, TransportProxyChosen: true, TransportProxyEnabled: enabled);
        var other = vpn with { Name = "other", Endpoint = "other.example:51821", TransportProxy = null, TransportProxyEnabled = false };
        var snapshot = new StatusSnapshot("1", null, [vpn, other], Active: false, SelectedTarget: vpn.Name, TransportProxies: agent.Summaries);
        host.Config.Apply(snapshot);
        host.Proxies.Apply(snapshot);
        host.Home.Apply(snapshot);
        if (!fromHome)
        {
            host.NavSettingsCommand.Execute(null);
        }

        var context = Open(vpn.Name);
        Assert.True(host.IsSettingsProxies);
        Assert.True(host.SettingsDetailOpen);
        Assert.True(host.Proxies.IsCatalogue);
        Assert.Equal(vpn.Name, host.Proxies.ConfigurationName);
        await (host.Proxies.CheckAllCommand.ExecutionTask ?? Task.CompletedTask).ConfigureAwait(true);
        var row = Assert.Single(host.Proxies.Items);
        Assert.Equal(First, row.Reference);
        Assert.True(row.IsSelected);

        await host.Proxies.OpenCardCommand.ExecuteAsync(row).ConfigureAwait(true);
        Assert.True(host.Proxies.ShowEditor);
        host.NavBackCommand.Execute(null);
        Assert.True(host.Proxies.IsCatalogue);
        Assert.Equal(vpn.Name, host.Proxies.ConfigurationName);
        CheckBack(context);

        var switched = snapshot with { SelectedTarget = other.Name };
        host.Home.Apply(switched);
        var otherContext = Open(other.Name);
        Assert.True(host.Proxies.IsCatalogue);
        Assert.Equal(other.Name, host.Proxies.ConfigurationName);
        await (host.Proxies.CheckAllCommand.ExecutionTask ?? Task.CompletedTask).ConfigureAwait(true);
        var otherRow = Assert.Single(host.Proxies.Items);
        Assert.Equal(Second, otherRow.Reference);
        Assert.False(otherRow.IsSelected);
        CheckBack(otherContext);
        Assert.DoesNotContain(agent.Commands, command => command.Op == IpcContract.OpSelectTransportProxy);

        ConfigTransportViewModel Open(string name)
        {
            if (fromHome)
            {
                host.OpenHomeProxyCommand.Execute(null);
                return Assert.IsAssignableFrom<ConfigTransportViewModel>(host.Config.ConfigTransport);
            }

            Assert.True(host.IsSettingsConfig);
            host.Config.OpenConfigFor(name);
            var editor = Assert.IsAssignableFrom<ConfigTransportViewModel>(host.Config.ConfigTransport);
            editor.ChooseProxyCommand.Execute(null);
            return editor;
        }

        void CheckBack(ConfigTransportViewModel editor)
        {
            host.NavBackCommand.Execute(null);
            Assert.False(host.Proxies.IsScoped);
            if (fromHome)
            {
                Assert.False(host.IsSettings);
                return;
            }

            Assert.True(host.IsSettingsConfig);
            Assert.Same(editor, host.Config.ConfigTransport);
        }
    }

    [Fact]
    public void CardOrderSurvivesRestartAndKeepsHiddenProxyPositions()
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var hidden = new ProxyReference("next-server", "proxy1");
            var prefs = new UiPreferences(true, folder.FullName) { ProxyCardOrder = [First, hidden, Second] };
            var agent = new Agent();
            var catalogue = new MainWindowViewModel(agent, prefs).Proxies;
            var visible = new StatusSnapshot("1", null, [], TransportProxies: [Summary(First), Summary(Second)]);
            catalogue.Apply(visible);
            var commands = agent.Commands.ToArray();
            catalogue.Items.Move(1, 0);
            catalogue.ApplyOrderCommand.Execute(null);
            catalogue.Apply(visible);
            Assert.Equal(new[] { Second, First }, catalogue.Items.Select(item => item.Reference));
            Assert.Equal(commands, agent.Commands.ToArray());

            var loaded = UiPreferences.Load(folder.FullName);
            var reopened = new MainWindowViewModel(agent, loaded).Proxies;
            reopened.Apply(visible with { TransportProxies = [Summary(First), Summary(Second), Summary(hidden)] });
            Assert.Equal(new[] { Second, hidden, First }, reopened.Items.Select(item => item.Reference));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("xhttp-runtime-missing", "Proxies_XhttpUnavailable")]
    [InlineData("xhttp-runtime-version", "Proxies_XhttpUnavailable")]
    [InlineData("xhttp-runtime-start", "Proxies_XhttpFailed")]
    [InlineData("xhttp-runtime-exited", "Proxies_XhttpFailed")]
    [InlineData("xhttp-runtime-timeout", "Proxies_XhttpFailed")]
    [InlineData("xhttp-version-timeout", "Proxies_XhttpFailed")]
    public void XhttpFailuresHaveLocalizedMessages(string code, string key)
    {
        Assert.Equal(Loc.Instance.Get(key), TransportProxyWords.Fault(code));
        Assert.DoesNotContain(code, TransportProxyWords.Fault(code), StringComparison.Ordinal);
    }

    [Fact]
    public void ReadOnlyLegacyUpdateRetainsItsTransportOption()
    {
        var summary = Summary(First);
        var editor = new TransportProxyEditorViewModel(new Agent(), summary: summary);
        var notices = new List<string?>();
        editor.PropertyChanged += (_, change) => notices.Add(change.PropertyName);
        editor.ApplySummary(summary with { Transport = "xhttp" });
        Assert.False(editor.Editable);
        Assert.True(editor.ShowLegacyTransport);
        Assert.Contains(nameof(editor.ShowLegacyTransport), notices);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void RegisteredProxiesDoNotSelectThemselves()
    {
        var editor = Settings(new Agent());
        editor.ApplyProxyCatalog([Summary(First), Summary(Second)], null, true);

        Assert.Null(editor.SelectedProxyChoice?.Reference);
        Assert.Equal(3, editor.ProxyChoices.Count);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void TheSourceDistinguishesEqualIds()
    {
        var editor = Settings(new Agent());
        editor.ApplyProxyCatalog([Summary(First), Summary(Second)], Second, true);

        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);
        Assert.Equal(3, editor.ProxyChoices.Count);
    }

    [Fact]
    public void AWithdrawnSelectionRemainsVisible()
    {
        var editor = Settings(new Agent());
        editor.ApplyProxyCatalog([Summary(First)], First, true);
        editor.ApplyProxyCatalog([], First, true);

        Assert.Equal(First, editor.SelectedProxyChoice?.Reference);
        Assert.Contains(Loc.Instance.Get("Proxies_Missing"), editor.SelectedProxyChoice!.Label, StringComparison.Ordinal);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task AnIncomingSnapshotPreservesAChoiceBeingSaved()
    {
        var reply = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { SelectionReply = reply.Task };
        var editor = Settings(agent);
        editor.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true);
        editor.SelectedProxyChoice = editor.ProxyChoices.Single(one => one.Reference == Second);
        editor.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true);
        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);
        Assert.True(editor.IsDirty);
        editor.Revert();
        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);
        reply.SetResult(new IpcAck(true, ""));
        await editor.SaveProxySelectionAsync().ConfigureAwait(false);
        editor.Revert();
        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task ExplicitNoneTravelsInItsOwnCommand()
    {
        var agent = new Agent();
        var editor = Settings(agent);
        editor.ApplyProxyCatalog([Summary(First)], First, true);
        editor.SelectedProxyChoice = editor.ProxyChoices.Single(one => one.Reference is null);

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        var command = Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpSelectTransportProxy));
        Assert.Equal(["vpn", "null", "off"], command.Args);
        Assert.DoesNotContain(agent.Commands, one => one.Args.Contains("explicit-legacy"));
    }

    [Fact]
    public async Task MtuChangesDoNotReselectAMissingProxy()
    {
        var agent = new Agent();
        var editor = Settings(agent);
        editor.ApplyProxyCatalog([], First, true);
        editor.MtuMode = (int)MtuMode.Custom;
        editor.Mtu = "1380";

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);
        Assert.Equal(First, editor.SelectedProxyChoice?.Reference);
    }

    [Fact]
    public async Task UnrelatedEditsDoNotRewriteADisabledLegacyBasicAuthUri()
    {
        var agent = new Agent();
        var context = new ConfigTransportViewModel(agent, "vpn", true, 1420, false, webSocketOpen: true,
            webSocketManual: true, endpoint: "vpn.example:51820",
            webSocketHost: "wss://account:password@relay.example:9443/legacy-path", webSocketPort: 9443);
        var summary = Summary(First) with { Legacy = true, CompatibleConfigs = ["vpn"] };
        context.ApplyProxyCatalog([summary], First, true, false);
        context.MtuMode = (int)MtuMode.Custom;
        context.Mtu = "1380";

        Assert.True(await context.CommitAsync().ConfigureAwait(false));

        var command = Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpSetWebSocket));
        Assert.Equal("1380", command.Args[2]);
        Assert.Equal(9, command.Args.Count);
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        context.CaptureBaseline();
        agent.Commands.Clear();
        context.SelectedProxyEnabled = true;

        Assert.True(await context.CommitAsync().ConfigureAwait(false));

        Assert.Equal(9, Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpSetWebSocket)).Args.Count);
        Assert.Equal(["vpn", JsonSerializer.Serialize(First, IpcJson.Options), "on"],
            Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpSelectTransportProxy)).Args);
    }

    [Fact]
    public void ConfigSnapshotsSeedTheOpenSettingsWithoutRecreatingThem()
    {
        var agent = new Agent();
        var config = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Config;
        var entry = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [], TransportProxy: Second, TransportProxyChosen: true);
        config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: [Summary(First), Summary(Second)]));
        config.OpenConfig = "vpn";
        var editor = config.ConfigTransport;
        Assert.NotNull(editor);
        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);

        config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: []));

        Assert.Same(editor, config.ConfigTransport);
        Assert.Equal(Second, editor.SelectedProxyChoice?.Reference);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task NewWebSocketUsesBearerAndTheHostAsDefaultSni()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.NotNull(agent.Saved);
        Assert.Equal("", agent.SaveId);
        Assert.Equal("bearer", agent.Saved.Auth.Scheme);
        Assert.Equal("cdn.example", agent.Saved.Tls.ServerName);
        Assert.Null(agent.Saved.Xhttp);
        Assert.Equal(First, editor.Reference);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task HttpCarriesTheExplicitSignedGetProfile()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        editor.TransportIndex = 1;
        editor.Credential = "63c77f4f-8501-4308-a32d-2a36ea0cb6ed";

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.NotNull(agent.Saved);
        Assert.Equal("hmac-sha256-v2", agent.Saved.Auth.Scheme);
        Assert.Equal(new OfferedProxyHttp(2, "GET", "header"), agent.Saved.Http);
        Assert.Null(agent.Saved.Xhttp);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task HttpMethodAndCertificateAreSavedAndReverted(int method, bool certificate)
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        editor.TransportIndex = 1;
        editor.MethodIndex = method;
        editor.UseCertificate = certificate;
        editor.Credential = "63c77f4f-8501-4308-a32d-2a36ea0cb6ed";
        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.Equal("http", agent.Saved!.Transport);
        Assert.Equal(method == 1 ? "POST" : "GET", agent.Saved.Http!.Method);
        Assert.Equal(method == 1 ? "body" : "header", agent.Saved.Http.DataPlacement);
        Assert.True(agent.Saved.Tls.Enabled);
        editor.MethodIndex = 1 - method;
        editor.UseCertificate = !certificate;
        Assert.True(editor.ConnectionChanged);
        editor.Revert();
        Assert.Equal(method, editor.MethodIndex);
        Assert.True(editor.UseCertificate);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task QuicUsesBearerAndRequiresACertificate()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        editor.UseCertificate = false;
        editor.TransportIndex = 2;
        Assert.True(editor.UseCertificate);
        Assert.False(editor.CertificateEditable);
        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.Equal("quic", agent.Saved!.Transport);
        Assert.Equal(new OfferedProxyQuic(1, "webtransport", "framed-stream"), agent.Saved.Quic);
        Assert.Equal("bearer", agent.Saved.Auth.Scheme);
        Assert.Null(agent.Saved.Http);
        Assert.Null(agent.Saved.Xhttp);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("path")]
    [InlineData("pin")]
    [InlineData("sni")]
    [InlineData("credential")]
    public async Task InvalidLocalFieldsPreventIpcWrites(string field)
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        switch (field)
        {
            case "name": editor.Name = new string('a', 65); break;
            case "host": editor.Host = "https://wrong.example"; break;
            case "port": editor.Port = "65536"; break;
            case "path": editor.Path = "bad/path"; break;
            case "pin": editor.Pin = "1234"; break;
            case "sni": editor.ServerName = "https://wrong.example"; break;
            case "credential": editor.Credential = "a b"; break;
        }

        Assert.False(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.Empty(agent.Commands);
        Assert.NotEmpty(editor.StatusMessage);
        Assert.True(editor.IsDirty);
    }

    [Fact]
    public async Task RejectedSavesKeepTheDraft()
    {
        var agent = new Agent { RejectSave = true };
        var editor = NewEditor(agent);

        Assert.False(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.True(editor.IsDirty);
        Assert.Null(editor.Reference);
        Assert.NotEmpty(editor.StatusMessage);
    }

    [Fact]
    public async Task ServerDetailsContainNoCredentialAndCannotBeSaved()
    {
        var agent = new Agent();
        var editor = new TransportProxyEditorViewModel(agent, summary: Summary(First));

        Assert.False(editor.Editable);
        Assert.True(editor.ShowCredential);
        Assert.Empty(editor.Credential);
        Assert.False(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.Empty(agent.Commands);
    }

    [Fact]
    public async Task LegacyEditsKeepTheirAuthSchemeAndTransport()
    {
        var agent = new Agent();
        var local = new CatalogTransportProxy(First, Definition() with { Auth = new OfferedProxyAuth("legacy", "user:password"), Path = "" }, true, true);
        var editor = new TransportProxyEditorViewModel(agent, local);
        Assert.False(editor.ModernEditable);
        editor.Path = "new-path";

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.NotNull(agent.Saved);
        Assert.Equal("legacy", agent.Saved.Auth.Scheme);
        Assert.Equal("websocket", agent.Saved.Transport);
        Assert.Equal("user:password", agent.Saved.Auth.Credential);
        Assert.Equal("new-path", agent.Saved.Path);
    }

    [Fact]
    public async Task LocalCardsLoadCredentialsOnlyWhenOpened()
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true), Summaries = [Summary(First) with { Local = true }] };
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot(agent.Summaries));

        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpGetTransportProxy);
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);

        Assert.NotNull(catalog.Editor);
        Assert.Empty(catalog.Editor.Credential);
        Assert.Equal("••••••••", catalog.Editor.CredentialPlaceholder);
        Assert.Single(agent.Commands.Where(one => one.Op == IpcContract.OpGetTransportProxy));
    }

    [Fact]
    public async Task HeartbeatsKeepTheOpenEditorAndItsUnsavedFields()
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true) };
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot([Summary(First) with { Local = true }]));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);
        var editor = catalog.Editor;
        Assert.NotNull(editor);
        editor.Name = "unfinished";
        var changes = new List<string?>();
        catalog.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        catalog.Apply(Snapshot([Summary(First) with { Name = "incoming", Local = true, Availability = TransportProxyAvailability.Available }]));

        Assert.Same(editor, catalog.Editor);
        Assert.Equal("unfinished", editor.Name);
        Assert.True(editor.IsDirty);
        Assert.Equal(Loc.Instance.Get("Proxies_Available"), editor.Availability);
        Assert.DoesNotContain(nameof(TransportProxiesViewModel.ShowEditor), changes);
    }

    [Fact]
    public async Task ServerDetailsFollowHelloWithoutBeingReopened()
    {
        var agent = new Agent();
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot([Summary(First)]));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);
        var editor = catalog.Editor;

        catalog.Apply(Snapshot([Summary(First) with { Name = "new front", Host = "new.example", Sources = ["other vpn"], Availability = TransportProxyAvailability.Available }]));

        Assert.Same(editor, catalog.Editor);
        Assert.Equal("new front", editor!.Name);
        Assert.Equal("new.example", editor.Host);
        Assert.Equal("other vpn", editor.Source);
        Assert.Equal(Loc.Instance.Get("Proxies_Available"), editor.Availability);
        Assert.False(editor.Editable);
        Assert.True(editor.ShowCredential);
        Assert.Empty(editor.Credential);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task AWithdrawnOpenDetailRetainsItsAddressAndShowsMissing()
    {
        var agent = new Agent();
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot([Summary(First)]));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);
        var editor = catalog.Editor;

        catalog.Apply(Snapshot([]));

        Assert.Same(editor, catalog.Editor);
        Assert.Equal("cdn.example", editor!.Host);
        Assert.Equal(Loc.Instance.Get("Proxies_Missing"), editor.Availability);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task AvailabilityProbeCompletesWithoutReplacingTheEditor()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { Summaries = [Summary(First)] };
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot([Summary(First)]));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);
        var editor = catalog.Editor;
        catalog.OpenForConfiguration(Settings(agent));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);
        editor = catalog.Editor;
        agent.ProbeReply = pending.Task;
        var probe = catalog.ProbeCommand.ExecuteAsync(null);
        Assert.True(catalog.IsProbing);
        Assert.Same(editor, catalog.Editor);

        agent.Summaries = [Summary(First) with { Availability = TransportProxyAvailability.Available }];
        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await probe.ConfigureAwait(false);

        Assert.False(catalog.IsProbing);
        Assert.Same(editor, catalog.Editor);
        Assert.Equal(Loc.Instance.Get("Proxies_Available"), editor!.Availability);
    }

    [Fact]
    public async Task AProbeTimeoutPreservesTheFailureAfterALateReply()
    {
        var pending = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { ProbeReply = pending.Task };
        var editor = new TransportProxyEditorViewModel(agent, summary: Summary(First));
        using var timeout = new CancellationTokenSource();
        var probe = editor.CheckAsync("vpn", cancellationToken: timeout.Token);

        timeout.Cancel();
        await probe.ConfigureAwait(false);
        var reason = TransportProxyWords.Fault("proxy-no-answer", new("connect", "timeout"));
        Assert.Equal(reason, editor.StatusMessage);
        Assert.False(editor.IsVerified);

        pending.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        Assert.Equal(reason, editor.StatusMessage);
        Assert.False(editor.IsVerified);
    }

    [Fact]
    public async Task DeleteReturnsToTheCatalogWithoutSelectingAnotherProxy()
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true), Summaries = [Summary(First) with { Local = true }] };
        var catalog = new MainWindowViewModel(agent, new UiPreferences(persist: false)).Proxies;
        catalog.Apply(Snapshot(agent.Summaries));
        await catalog.OpenCardCommand.ExecuteAsync(catalog.Items[0]).ConfigureAwait(false);

        await catalog.DeleteCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.True(catalog.IsCatalogue);
        Assert.Empty(catalog.Items);
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);
    }

    [Fact]
    public async Task AnUnrelatedProxySavePreservesADeferredReconnectOffer()
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true), Summaries = [Summary(First) with { Local = true }] };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false)) { Nav = "settings", SettingsSection = "proxies" };
        shell.Proxies.Apply(Snapshot(agent.Summaries));
        shell.Home.RestartPending = true;
        Assert.True(shell.ShowReconnectBar);
        shell.DismissReconnectCommand.Execute(null);
        await shell.Proxies.OpenCardCommand.ExecuteAsync(shell.Proxies.Items[0]).ConfigureAwait(false);
        shell.Proxies.Editor!.Name = "Unused renamed proxy";

        await SaveCheckedAsync(shell.Proxies).ConfigureAwait(false);

        Assert.NotNull(agent.Saved);
        Assert.True(shell.Home.RestartPending);
        Assert.False(shell.ShowReconnectBar);
    }

    [Fact]
    public async Task AConfigSaveWithoutConnectionChangesPreservesADeferredReconnectOffer()
    {
        var shell = new MainWindowViewModel(new Agent(), new UiPreferences(persist: false)) { Nav = "settings", SettingsSection = "config" };
        shell.Home.RestartPending = true;
        Assert.True(shell.ShowReconnectBar);
        shell.DismissReconnectCommand.Execute(null);

        await shell.Config.SaveSectionCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.True(shell.Home.RestartPending);
        Assert.False(shell.ShowReconnectBar);
        shell.Home.RestartPending = false;
        shell.Home.RestartPending = true;
        Assert.True(shell.ShowReconnectBar);
    }

    [Fact]
    public async Task ChangingAUsedProxyRearmsADeferredReconnectOffer()
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true), Summaries = [Summary(First) with { Local = true }] };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false)) { Nav = "settings", SettingsSection = "proxies" };
        shell.Config.Apply(new StatusSnapshot("1", "vpn",
            [new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Connected, [], TransportProxy: First, TransportProxyChosen: true)], [],
            Active: true, RestartRequired: true, TransportProxies: agent.Summaries));
        shell.Proxies.Apply(Snapshot(agent.Summaries));
        shell.Home.RestartPending = true;
        shell.DismissReconnectCommand.Execute(null);
        await shell.Proxies.OpenCardCommand.ExecuteAsync(shell.Proxies.Items[0]).ConfigureAwait(false);
        shell.Proxies.Editor!.Credential = "changed-token";

        await SaveCheckedAsync(shell.Proxies).ConfigureAwait(false);

        Assert.NotNull(agent.Saved);
        Assert.True(shell.ShowReconnectBar);
    }

    [Fact]
    public void ProxyEditorDistinguishesConnectionParametersFromItsLabel()
    {
        var editor = new TransportProxyEditorViewModel(new Agent(), new CatalogTransportProxy(First, Definition(), true));

        editor.Name = "Renamed";
        Assert.True(editor.IsDirty);
        Assert.False(editor.ConnectionChanged);
        editor.Credential = "changed-token";
        Assert.True(editor.ConnectionChanged);
    }

    private static ConfigTransportViewModel Settings(Agent agent) => new(agent, "vpn", false, 1420, false, endpoint: "vpn.example:51820");

    [Fact]
    public async Task ALocalRestrictionRequiresValidTargetsAndTravelsInTheSavedDefinition()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        editor.Restricted = true;
        Assert.False(editor.CanCommit());
        Assert.Equal(Loc.Instance.Get("Proxies_InvalidTargets"), editor.StatusMessage);
        editor.TargetsText = "VPN.EXAMPLE.:443\n[2001:db8::1]:51820";

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.True(agent.Saved!.Targets!.Restricted);
        Assert.Equal([new ProxyDestination("2001:db8::1", 51820), new("vpn.example", 443)], agent.Saved.Targets.Destinations);
    }

    [Fact]
    public void LocalRestrictionEditsRevertWithoutChangingTheConnectionDefinition()
    {
        var definition = Definition() with { Targets = new(true, [new("vpn.example", 443)]) };
        var editor = new TransportProxyEditorViewModel(new Agent(), new CatalogTransportProxy(First, definition, true));
        editor.TargetsText = "other.example:443";
        Assert.True(editor.IsDirty);
        Assert.False(editor.ConnectionChanged);

        editor.Revert();
        Assert.Equal("vpn.example:443", editor.TargetsText);
        Assert.True(editor.Restricted);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void ServerRestrictionsRemainReadOnlyAndFollowHello()
    {
        var summary = Summary(First) with { Targets = new(true, [new("vpn.example", 443)]) };
        var editor = new TransportProxyEditorViewModel(new Agent(), summary: summary);
        Assert.True(editor.ShowTargets);
        Assert.False(editor.ModernEditable);
        Assert.True(editor.Restricted);
        Assert.Equal("vpn.example:443", editor.TargetsText);

        editor.ApplySummary(summary with { Targets = new(true, [new("other.example", 51820)]) });
        Assert.Equal("other.example:51820", editor.TargetsText);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void IncompatibleChoicesAreFilteredWhileASavedChoiceRemainsVisible()
    {
        var editor = Settings(new Agent());
        var restricted = Summary(First) with { Targets = new(true, [new("other.example", 443)]), CompatibleConfigs = [] };
        editor.ApplyProxyCatalog([restricted, Summary(Second)], null, true);
        Assert.DoesNotContain(editor.ProxyChoices, one => one.Reference == First);
        Assert.Contains(editor.ProxyChoices, one => one.Reference == Second);

        editor.ApplyProxyCatalog([restricted, Summary(Second)], First, true);
        Assert.Equal(First, editor.SelectedProxyChoice!.Reference);
        Assert.Contains(Loc.Instance.Get("Proxies_TargetDenied"), editor.SelectedProxyChoice.Label, StringComparison.Ordinal);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void UnsupportedRuntimeRemainsVisibleOnlyForItsExistingSelection()
    {
        var editor = Settings(new Agent());
        var unsupported = Summary(First) with
        {
            Availability = TransportProxyAvailability.Unavailable, Fault = "proxy-platform-unsupported", CompatibleConfigs = [],
        };
        editor.ApplyProxyCatalog([unsupported, Summary(Second)], null, true);
        Assert.DoesNotContain(editor.ProxyChoices, one => one.Reference == First);
        editor.ApplyProxyCatalog([unsupported, Summary(Second)], First, true);
        Assert.Equal(First, editor.SelectedProxyChoice!.Reference);
        Assert.False(editor.SelectedProxyChoice.IsSelectable);
        Assert.False(editor.SelectedProxyAvailable);
        Assert.Equal(Loc.Instance.Get("Proxies_PlatformUnsupported"), editor.SelectedProxyFault);
        Assert.Contains(Loc.Instance.Get("Proxies_PlatformUnsupported"), editor.SelectedProxyChoice.Label, StringComparison.Ordinal);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void ImportedConfigurationsUseTheDraftDestinationAndLegacyIssuer()
    {
        var editor = Settings(new Agent());
        editor.SeedProxyTarget("[Peer]\nPublicKey = server-key\nEndpoint = vpn.example:443");
        var legacy = Summary(First) with { Legacy = true, LegacyIssuer = "other-server", LegacyPort = 443, CompatibleConfigs = [] };
        var modern = Summary(Second) with { Targets = new(true, [new("vpn.example", 443)]), CompatibleConfigs = [] };
        editor.ApplyProxyCatalog([legacy, modern], null, true);

        Assert.DoesNotContain(editor.ProxyChoices, one => one.Reference == First);
        Assert.Contains(editor.ProxyChoices, one => one.Reference == Second);
    }

    [Theory]
    [InlineData("other.example:443", true)]
    [InlineData("vpn.example:51820\nother.example:443", false)]
    public async Task RestrictionEditsRearmOnlyWhenTheRunningDestinationChangesPermission(string targets, bool rearm)
    {
        var agent = new Agent { Local = new CatalogTransportProxy(First, Definition(), true), Summaries = [Summary(First) with { Local = true }] };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false)) { Nav = "settings", SettingsSection = "proxies" };
        shell.Config.Apply(new StatusSnapshot("1", "vpn",
            [new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Connected, [], TransportProxy: First, TransportProxyChosen: true)], [],
            Active: true, RestartRequired: true, TransportProxies: agent.Summaries));
        shell.Proxies.Apply(Snapshot(agent.Summaries));
        shell.Home.RestartPending = true;
        shell.DismissReconnectCommand.Execute(null);
        await shell.Proxies.OpenCardCommand.ExecuteAsync(shell.Proxies.Items[0]).ConfigureAwait(false);
        shell.Proxies.Editor!.Restricted = true;
        shell.Proxies.Editor.TargetsText = targets;

        await SaveCheckedAsync(shell.Proxies).ConfigureAwait(false);

        Assert.NotNull(agent.Saved);
        Assert.Equal(rearm, shell.ShowReconnectBar);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    public async Task PolicyEditsUseTheRunningCarrierAfterAnotherProxyWasSavedAndThePromptDismissed(bool editRunning, bool actualUdp, bool rearm)
    {
        var edited = editRunning ? First : Second;
        var agent = new Agent { Local = new CatalogTransportProxy(edited, Definition() with { Id = edited.Id }, true),
            Summaries = [Summary(edited) with { Local = true }] };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false)) { Nav = "settings", SettingsSection = "proxies" };
        shell.Config.Apply(new StatusSnapshot("1", "vpn",
            [new ConfigEntry("vpn", "draft.example:443", false, ConnectionStatus.Connected, [], TransportProxy: Second, TransportProxyChosen: true,
                RunningTransport: new RunningTransportProxy(actualUdp ? null : First, "actual.example", 51820))], [],
            Active: true, RestartRequired: true, TransportProxies: agent.Summaries));
        shell.Proxies.Apply(Snapshot(agent.Summaries));
        shell.Home.RestartPending = true;
        shell.DismissReconnectCommand.Execute(null);
        await shell.Proxies.OpenCardCommand.ExecuteAsync(shell.Proxies.Items[0]).ConfigureAwait(false);
        shell.Proxies.Editor!.Restricted = true;
        shell.Proxies.Editor.TargetsText = "draft.example:443";

        await SaveCheckedAsync(shell.Proxies).ConfigureAwait(false);

        Assert.NotNull(agent.Saved);
        Assert.Equal(rearm, shell.ShowReconnectBar);
    }

    [Fact]
    public async Task ALocalDraftRequiresACompletedCheckOfItsCurrentFields()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        Assert.False(await editor.CommitAsync().ConfigureAwait(false));
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSaveTransportProxy);
        await editor.CheckAsync("vpn").ConfigureAwait(false);
        Assert.True(editor.IsVerified);
        editor.Path = "changed";
        Assert.False(editor.IsVerified);
        Assert.False(await editor.CommitAsync().ConfigureAwait(false));
        await editor.CheckAsync("vpn").ConfigureAwait(false);
        Assert.True(await editor.CommitAsync().ConfigureAwait(false));
        Assert.Equal("changed", agent.Saved!.Path);
    }

    [Fact]
    public async Task ADelayedSuccessfulCheckCannotApproveEditedFields()
    {
        var reply = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { ProbeReply = reply.Task };
        var editor = NewEditor(agent);
        var check = editor.CheckAsync("vpn");
        editor.Host = "other.example";
        reply.SetResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
        await check.ConfigureAwait(false);
        Assert.False(editor.IsVerified);
        Assert.False(await editor.CommitAsync().ConfigureAwait(false));
        Assert.Null(agent.Saved);
    }

    [Fact]
    public async Task AChangedPublicationInvalidatesASuccessfulCheck()
    {
        var agent = new Agent();
        var summary = Summary(First) with { DefinitionStamp = "first" };
        var editor = new TransportProxyEditorViewModel(agent, new CatalogTransportProxy(First, Definition(), true), summary, "vpn");
        await editor.CheckAsync("vpn").ConfigureAwait(false);
        Assert.True(editor.IsVerified);
        editor.ApplySummary(summary with { DefinitionStamp = "second", Targets = new(true, [new("other.example", 443)]) });
        Assert.False(editor.IsVerified);
        Assert.False(await editor.CommitAsync().ConfigureAwait(false));
    }

    [Fact]
    public async Task PickerSavesIndependentSelectionsInTheDisplayedOrder()
    {
        var unavailable = First with { Id = "missing" };
        var agent = new Agent
        {
            Summaries = [Summary(First), Summary(Second) with { Transport = "http" }],
            Failover = new ProxyFailoverPlan(true, false, [unavailable], [unavailable], []),
        };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        var context = Settings(agent);
        context.ApplyProxyPlan(agent.Failover);
        Assert.False(context.CanEnableSelectedProxy);
        shell.Proxies.OpenForConfiguration(context);

        var first = shell.Proxies.Items.Single(row => row.Reference == First);
        var second = shell.Proxies.Items.Single(row => row.Reference == Second);
        await shell.Proxies.SetProxySelectedAsync(second, true).ConfigureAwait(false);
        await shell.Proxies.SetProxySelectedAsync(first, true).ConfigureAwait(false);
        Assert.True(first.IsSelected);
        Assert.True(second.IsSelected);
        Assert.Equal([First, Second], context.SelectedProxyReferences);
        Assert.True(context.CanEnableSelectedProxy);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(agent.Failover!.Enabled);
        Assert.Equal([unavailable, First, Second], agent.Failover.Order);
        Assert.Null(shell.Proxies.Editor);

        shell.Proxies.Items.Move(1, 0);
        await shell.Proxies.ApplyOrderCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal([Second, First], context.SelectedProxyReferences);
        Assert.Equal([Second, First], shell.Proxies.Items.Select(row => row.Reference));

        var reopened = Settings(agent);
        reopened.ApplyProxyPlan(agent.Failover);
        shell.Proxies.OpenForConfiguration(reopened);
        Assert.Equal([Second, First], shell.Proxies.Items.Select(row => row.Reference));
        Assert.All(shell.Proxies.Items, row => Assert.True(row.IsSelected));
        Assert.False(reopened.SelectedProxyEnabled);
        Assert.True(reopened.CanEnableSelectedProxy);

        await shell.Proxies.SetProxySelectedAsync(shell.Proxies.Items[0], false).ConfigureAwait(false);
        Assert.Equal([First], reopened.SelectedProxyReferences);
        await shell.Proxies.SetProxySelectedAsync(shell.Proxies.Items.Single(row => row.Reference == First), false).ConfigureAwait(false);
        Assert.Empty(reopened.SelectedProxyReferences);
        Assert.False(reopened.CanEnableSelectedProxy);
        Assert.False(agent.Failover!.Enabled);
        Assert.Contains(unavailable, agent.Failover.Disabled);
        Assert.DoesNotContain(agent.Commands, one => one.Op is IpcContract.OpSelectTransportProxy or IpcContract.OpSetWebSocket);
    }

    [Fact]
    public async Task ProxyOrderModeIsIndependentOfUsageAndExcludedRows()
    {
        var excluded = First with { Id = "disabled" };
        var order = new[] { Second, excluded, First };
        var plan = new ProxyFailoverPlan(true, false, order, [excluded], []) { FollowServerOrder = true };
        using var agent = new Agent
        {
            Summaries = [Summary(First), Summary(Second), Summary(excluded)],
            Failover = plan,
        };
        var preferences = new UiPreferences(persist: false);
        var shell = new MainWindowViewModel(agent, preferences);
        var context = Settings(agent);
        context.ApplyProxyPlan(plan);
        var catalogue = shell.Proxies;
        catalogue.OpenForConfiguration(context);

        Assert.True(catalogue.ShowOrderMode);
        Assert.Equal(0, catalogue.OrderModeIndex);
        var canReorder = catalogue.ApplyOrderCommand.CanExecute(null);
        Assert.False(canReorder);
        var primary = Assert.Single(catalogue.Items, row => row.IsPrimary);
        Assert.Equal(Second, primary.Reference);

        var first = Assert.Single(catalogue.Items, row => row.Reference == First);
        await catalogue.SetPriorityAsync(first, TunnelRoles.Lead).ConfigureAwait(false);
        Assert.DoesNotContain(agent.Commands, command => command.Op == IpcContract.OpProxyFailover && command.Args.Count > 1);

        await catalogue.ChangeOrderModeAsync(1).ConfigureAwait(false);
        Assert.Equal(1, catalogue.OrderModeIndex);
        canReorder = catalogue.ApplyOrderCommand.CanExecute(null);
        Assert.True(canReorder);
        await catalogue.SetPriorityAsync(first, TunnelRoles.Lead).ConfigureAwait(false);
        Assert.Equal([First, Second], context.SelectedProxyReferences);

        await catalogue.ChangeOrderModeAsync(0).ConfigureAwait(false);
        Assert.Equal(0, catalogue.OrderModeIndex);
        canReorder = catalogue.ApplyOrderCommand.CanExecute(null);
        Assert.False(canReorder);
        Assert.False(context.SelectedProxyEnabled);
        var disabled = Assert.Single(agent.Failover!.Disabled);
        Assert.Equal(excluded, disabled);
        var modeCommands = agent.Commands.Where(command => command.Op == IpcContract.OpProxyFailover && command.Args.Count == 2);
        var modes = modeCommands.Select(command => command.Args[1]);
        Assert.Equal(["custom", "server"], modes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DraftProxySelectionsPreserveOtherCandidatesAndUsageFromTheImport(bool useProxies)
    {
        var imported = First with { Id = "imported" };
        var agent = new Agent { Failover = new ProxyFailoverPlan(true, useProxies, [imported], [], []) };
        var context = new ConfigTransportViewModel(agent, string.Empty, false, 1420, false);
        await context.SetProxyListSelectionAsync(Second, true, [First, Second]).ConfigureAwait(false);
        await context.SetProxyListSelectionAsync(First, true, [First, Second]).ConfigureAwait(false);
        Assert.True(context.IsDirty);
        Assert.Empty(agent.Commands);

        context.Retarget("vpn");
        Assert.True(await context.CommitAsync().ConfigureAwait(false));

        Assert.Equal([imported, First, Second], agent.Failover!.Order);
        Assert.Equal([Second, First], agent.Failover.Manual);
        Assert.Empty(agent.Failover.Disabled);
        Assert.Equal(useProxies, agent.Failover.Enabled);
    }

    [Fact]
    public async Task AnEmptySelectionDisablesUsageUntilAProxyIsChosen()
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First)], null, false, true);
        context.SelectedProxyEnabled = true;
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(context.CanEnableSelectedProxy);
        Assert.Empty(agent.Commands);
        context.SelectFromPicker(Summary(First), true);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.False(context.SelectedProxyEnabled);
        Assert.True(context.CanEnableSelectedProxy);
        Assert.False(context.IsDirty);
        context.Revert();
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
    }

    [Fact]
    public async Task TheFirstChoiceSavesWhileUsageRemainsDisabled()
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First)], null, true, true);
        context.SelectFromPicker(Summary(First), true);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Equal(["vpn", JsonSerializer.Serialize(First, IpcJson.Options), "off"],
            Assert.Single(agent.Commands).Args);
        Assert.False(context.IsDirty);
        var reopened = Settings(agent);
        reopened.ApplyProxyCatalog([Summary(First)], First, true, false);
        Assert.Equal(First, reopened.SelectedProxyChoice?.Reference);
        Assert.False(reopened.SelectedProxyEnabled);
        Assert.True(reopened.CanEnableSelectedProxy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavedUsageIsNotUndoneByCancellingOtherSettings(bool enabled)
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First)], First, true, enabled);
        context.MtuMode = (int)MtuMode.Custom;
        context.Mtu = "1300";
        context.SelectedProxyEnabled = !enabled;
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.True(context.IsDirty);
        Assert.All(agent.Commands, one => Assert.Equal(IpcContract.OpSelectTransportProxy, one.Op));
        context.Revert();
        Assert.Equal(!enabled, context.SelectedProxyEnabled);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.False(context.IsDirty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UsageIsSavedImmediatelyWithoutChangingTheSelectedReference(bool enabled)
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First)], First, true, !enabled);
        context.SelectedProxyEnabled = enabled;
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Equal(["vpn", JsonSerializer.Serialize(First, IpcJson.Options), enabled ? "on" : "off"],
            Assert.Single(agent.Commands).Args);
        Assert.False(context.IsDirty);
        var reopened = Settings(agent);
        reopened.ApplyProxyCatalog([Summary(First)], First, true, enabled);
        Assert.Equal(First, reopened.SelectedProxyChoice?.Reference);
        Assert.Equal(enabled, reopened.SelectedProxyEnabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangingTheChoiceImmediatelyPreservesItsUsage(bool enabled)
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true, enabled);
        context.SelectFromPicker(Summary(Second), true);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.Equal(enabled, context.SelectedProxyEnabled);
        Assert.Equal(["vpn", JsonSerializer.Serialize(Second, IpcJson.Options), enabled ? "on" : "off"],
            Assert.Single(agent.Commands).Args);
        Assert.False(context.IsDirty);
        context.Revert();
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
    }

    [Fact]
    public async Task ClearingTheSelectedProxySavesNoReferenceAndDisablesUsage()
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true, true);
        context.SelectFromPicker(Summary(Second), false);
        Assert.False(context.IsDirty);
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        context.SelectFromPicker(Summary(First), false);
        Assert.Null(context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(context.CanEnableSelectedProxy);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.False(context.IsDirty);
        context.SelectedProxyEnabled = true;
        Assert.False(context.SelectedProxyEnabled);

        Assert.True(await context.CommitAsync().ConfigureAwait(false));
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy
            && one.Args.SequenceEqual(new[] { "vpn", "null", "off" }));
    }

    [Fact]
    public async Task ARejectedSelectionKeepsItsReferenceAndUsagePending()
    {
        var agent = new Agent { RejectSelection = true };
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true, false);
        context.SelectFromPicker(Summary(Second), true);
        context.SelectedProxyEnabled = true;

        Assert.False(await context.CommitAsync().ConfigureAwait(false));
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.True(context.SelectedProxyEnabled);
        Assert.True(context.IsDirty);
        Assert.True(context.ConnectionChanged);
        Assert.NotEmpty(context.StatusMessage);
        context.Revert();
        Assert.Equal(First, context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(context.IsDirty);
    }

    [Fact]
    public void LocalsAreVisibleOnlyForTheirOwnerAndCdnUsesTheSameDestinationRules()
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.SeedProxyTarget("[Peer]\nEndpoint = vpn.example:443");
        Assert.True(context.AllowsProxy(Summary(First) with { Local = true, OwnerConfig = "vpn" }));
        Assert.False(context.AllowsProxy(Summary(First) with { Local = true, OwnerConfig = "other" }));
        Assert.True(context.AllowsProxy(Summary(First) with { Cdn = true, Scope = "selected", Targets = new(true, [new("vpn.example", 443)]) }));
        Assert.False(context.AllowsProxy(Summary(First) with { Cdn = true, Scope = "selected", Targets = new(true, [new("other.example", 443)]) }));
    }

    [Fact]
    public async Task ChangesDuringAProxySavePersistTheLastChoiceAndUsage()
    {
        var reply = new TaskCompletionSource<IpcAck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new Agent { SelectionReply = reply.Task };
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true, false);
        context.SelectedProxyEnabled = true;
        context.SelectFromPicker(Summary(Second), true);
        context.SelectedProxyEnabled = false;
        context.ApplyProxyCatalog([Summary(First), Summary(Second)], First, true, false);
        Assert.Equal(Second, context.SelectedProxyChoice?.Reference);
        Assert.False(context.SelectedProxyEnabled);
        agent.SelectionReply = null;
        reply.SetResult(new IpcAck(true, ""));
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Equal(2, agent.Commands.Count);
        Assert.Equal(["vpn", JsonSerializer.Serialize(Second, IpcJson.Options), "off"], agent.Commands.Last().Args);
        Assert.False(context.IsDirty);
    }

    [Fact]
    public async Task AFailedImmediateSaveIsVisibleInTheCatalogue()
    {
        var agent = new Agent { RejectSelection = true, Summaries = [Summary(First)] };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        var context = Settings(agent);
        context.ApplyProxyCatalog(agent.Summaries, null, true, false);
        shell.Proxies.OpenForConfiguration(context);
        var row = Assert.Single(shell.Proxies.Items);
        await shell.Proxies.SetProxySelectedAsync(row, true).ConfigureAwait(false);
        Assert.NotEmpty(shell.Proxies.CatalogueError);
        Assert.False(row.IsSelected);
        Assert.Empty(context.SelectedProxyReferences);
    }

    [Fact]
    public async Task ProxyChangesInAnUnsavedConfigurationDoNotSendCommands()
    {
        var agent = new Agent();
        var context = new ConfigTransportViewModel(agent, "", false, 1420, false);
        context.ApplyProxyCatalog([Summary(First)], null, false, false);
        context.SelectFromPicker(Summary(First), true);
        context.SelectedProxyEnabled = true;
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        Assert.Empty(agent.Commands);
        Assert.True(context.IsDirty);
    }

    [Fact]
    public async Task TheSavedSelectionControlsUsageInSettingsAndTheConfigurationCard()
    {
        var agent = new Agent();
        var host = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        var summary = Summary(First) with { CompatibleConfigs = ["vpn"] };
        var entry = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            TransportProxyChosen: true, TransportProxyEnabled: false);
        host.Config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: [summary]));
        host.Config.OpenConfig = "vpn";
        var context = Assert.IsAssignableFrom<ConfigTransportViewModel>(host.Config.ConfigTransport);
        var card = Assert.Single(host.Config.Configs);
        Assert.False(context.CanEnableSelectedProxy);
        Assert.False(card.CanToggleProxy);
        context.SelectFromPicker(summary, true);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        entry = entry with { TransportProxy = First };
        host.Config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: [summary]));
        Assert.True(context.CanEnableSelectedProxy);
        Assert.True(card.CanToggleProxy);
        await card.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.True(card.ProxyEnabled);
        Assert.Equal("on", agent.Commands.Last(one => one.Op == IpcContract.OpSelectTransportProxy).Args[2]);
        entry = entry with { TransportProxyEnabled = true };
        host.Config.Apply(new StatusSnapshot("1", null, [entry], [], TransportProxies: [summary]));
        Assert.True(context.SelectedProxyEnabled);
        context.SelectFromPicker(summary, false);
        await context.SaveProxySelectionAsync().ConfigureAwait(false);
        host.Config.Apply(new StatusSnapshot("1", null, [entry with { TransportProxy = null, TransportProxyEnabled = false }], [], TransportProxies: [summary]));
        Assert.False(context.CanEnableSelectedProxy);
        Assert.False(context.SelectedProxyEnabled);
        Assert.False(card.CanToggleProxy);
        Assert.False(card.ProxyEnabled);
    }

    [Fact]
    public async Task HomeListAndEditorShareProxyUsage()
    {
        var order = new[] { Second, First };
        var plan = new ProxyFailoverPlan(true, false, order, [], []);
        var firstSummary = Summary(First);
        var secondSummary = Summary(Second);
        var agent = new Agent { Failover = plan, Summaries = [firstSummary, secondSummary] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var entry = new ConfigEntry("vpn", "vpn.example:51820", false, ConnectionStatus.Disconnected, []);
        ApplyPlan(plan);
        host.Config.OpenConfig = entry.Name;
        var editor = Assert.IsAssignableFrom<ConfigTransportViewModel>(host.Config.ConfigTransport);
        var row = Assert.Single(host.Config.Configs);
        var home = Assert.IsType<ConfigItemViewModel>(host.Home.ActiveConfig);
        CheckUsage(true, false);
        Assert.Equal(order, editor.SelectedProxyReferences);

        await home.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, true);
        Assert.Equal(order, agent.Failover!.Order);
        Assert.Empty(agent.Failover.Disabled);

        await editor.ToggleSelectedProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, false);
        Assert.Equal(order, editor.SelectedProxyReferences);

        await row.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, true);
        await editor.SetProxyListSelectionAsync(Second, false, order).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, true);
        Assert.Equal(First, home.SelectedProxyReference);

        await editor.SetProxyListSelectionAsync(First, false, order).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(false, false);
        Assert.Null(home.SelectedProxyReference);

        await editor.SetProxyListSelectionAsync(Second, true, order).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, false);
        Assert.Equal(Second, home.SelectedProxyReference);

        await home.ToggleProxyCommand.ExecuteAsync(null).ConfigureAwait(true);
        ApplyPlan(agent.Failover);
        CheckUsage(true, true);
        ApplyPlan(null);
        CheckUsage(false, false);
        Assert.Empty(editor.SelectedProxyReferences);
        Assert.Null(home.SelectedProxyReference);
        Assert.DoesNotContain(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy);

        void ApplyPlan(ProxyFailoverPlan? saved)
        {
            var updated = entry with
            {
                TransportProxy = saved is null ? null : Second,
                TransportProxyEnabled = saved?.Enabled ?? false,
                TransportProxyAutomatic = saved?.Automatic ?? false,
                TransportProxyPlan = saved,
            };
            var snapshot = new StatusSnapshot("1", null, [updated], [], Active: false, SelectedTarget: entry.Name, TransportProxies: agent.Summaries);
            host.Config.Apply(snapshot);
            host.Home.Apply(snapshot);
        }

        void CheckUsage(bool canToggle, bool enabled)
        {
            Assert.Same(row, home);
            Assert.Same(home, host.Home.ActiveConfig);
            Assert.Same(editor, host.Config.ConfigTransport);
            var tag = Assert.Single(row.Tags, tag => tag.Command == row.ToggleProxyCommand);
            Assert.Same(home.ToggleProxyCommand, tag.Command);
            var interactive = home.ToggleProxyCommand.CanExecute(null);
            Assert.Equal(canToggle, interactive);
            Assert.Equal(canToggle, home.CanToggleProxy);
            Assert.Equal(canToggle, editor.CanEnableSelectedProxy);
            Assert.Equal(enabled, tag.On);
            Assert.Equal(enabled, home.ProxyEnabled);
            Assert.Equal(enabled, editor.SelectedProxyEnabled);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExplicitAnonymousDraftsNeverReuseAStoredPrivateToken(int transport)
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        editor.TransportIndex = transport;
        editor.Anonymous = true;
        await editor.CheckAsync("vpn").ConfigureAwait(false);
        Assert.True(await editor.CommitAsync().ConfigureAwait(false));
        Assert.True(agent.Saved!.Anonymous);
        Assert.Equal(transport == 1 ? "f4514728-b141-4b09-a1fe-4a5a5f83cf51" : "", agent.Saved.Auth.Credential);
        Assert.Equal("Authorization", agent.Saved.Auth.Header);
    }

    [Fact]
    public async Task ChangingTheConfigurationDestinationInvalidatesItsLocalCheck()
    {
        var summary = Summary(First) with { Local = true, OwnerConfig = "vpn" };
        var agent = new Agent { Summaries = [summary], Local = new(First, Definition(), Local: true, OwnerConfig: "vpn") };
        var shell = new MainWindowViewModel(agent, new UiPreferences(persist: false));
        var context = Settings(agent);
        context.ApplyProxyCatalog([summary], First, true);
        shell.Proxies.OpenForConfiguration(context);
        await shell.Proxies.OpenCardCommand.ExecuteAsync(Assert.Single(shell.Proxies.Items)).ConfigureAwait(false);
        await shell.Proxies.ProbeCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.True(shell.Proxies.CanSave);
        context.SeedEndpoint("other.example:51820");
        Assert.False(shell.Proxies.CanSave);
        Assert.False(shell.Proxies.Editor!.IsVerified);
    }

    [Fact]
    public async Task ADraftCheckCarriesTheCurrentConfigurationDestination()
    {
        var agent = new Agent();
        var editor = NewEditor(agent);
        await editor.CheckAsync("vpn", new("new.example", 51821)).ConfigureAwait(false);
        var command = Assert.Single(agent.Commands);
        Assert.Equal(IpcContract.OpProbeTransportProxyDraft, command.Op);
        Assert.Equal(["new.example", "51821"], command.Args.Skip(3));
    }

    [Fact]
    public void AFormerGlobalProxyPageReturnsToConfigurationsOnStartup()
    {
        var shell = new MainWindowViewModel(new Agent(), new UiPreferences(persist: false) { SettingsSection = "proxies" });
        Assert.Equal("config", shell.SettingsSection);
        Assert.False(shell.Proxies.IsScoped);
    }

    [Fact]
    public async Task AWithdrawnProxyCanBeDisabledWithoutForgettingItsReference()
    {
        var agent = new Agent();
        var context = Settings(agent);
        context.ApplyProxyCatalog([Summary(First) with { Missing = true }], First, true, true);
        Assert.True(context.CanEnableSelectedProxy);
        context.SelectedProxyEnabled = false;
        Assert.False(context.CanEnableSelectedProxy);
        Assert.Equal(First, context.SelectedProxyChoice!.Reference);
        Assert.True(await context.CommitAsync().ConfigureAwait(false));
        Assert.Contains(agent.Commands, one => one.Op == IpcContract.OpSelectTransportProxy && one.Args[2] == "off");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Authorization")]
    public async Task ExistingHttpEditsPreserveAuthorizationAndConnectionSettings(string? header)
    {
        var proxy = Definition() with
        {
            Transport = "http", Port = 8443, Tls = new("cdn.example", new string('a', 64), true),
            Auth = new("hmac-sha256-v2", "63c77f4f85014308a32d2a36ea0cb6ed", header),
            Http = new(2, "GET", "header"),
        };
        var agent = new Agent();
        var editor = new TransportProxyEditorViewModel(agent, new CatalogTransportProxy(First, proxy, true));
        Assert.False(editor.IsDirty);
        Assert.Empty(editor.Credential);
        editor.Path = "changed";

        Assert.True(await CommitCheckedAsync(editor).ConfigureAwait(false));
        Assert.Equal(proxy.Auth, agent.Saved!.Auth);
        Assert.Equal(proxy.Tls, agent.Saved.Tls);
        Assert.Equal(proxy.Port, agent.Saved.Port);
    }

    private static async Task<bool> CommitCheckedAsync(TransportProxyEditorViewModel editor)
    {
        if (editor.Editable)
        {
            await editor.CheckAsync("vpn").ConfigureAwait(false);
        }

        return await editor.CommitAsync().ConfigureAwait(false);
    }

    private static Task<bool> CommitCheckedAsync(ConfigTransportViewModel editor) => editor.CommitAsync();

    private static async Task SaveCheckedAsync(TransportProxiesViewModel catalog)
    {
        if (catalog.Editor is { } editor)
        {
            await editor.CheckAsync("vpn").ConfigureAwait(false);
        }

        await catalog.SaveSectionCommand.ExecuteAsync(null).ConfigureAwait(false);
    }

    private static TransportProxySummary Summary(ProxyReference reference) => new(reference, "front", "websocket", "cdn.example", 443, "vpn", false, [reference == First ? "office" : "home"]);
    private static OfferedProxy Definition() => new(First.Id, "front", "websocket", "cdn.example", 443, "vpn", new OfferedProxyTls("cdn.example", ""), new OfferedProxyAuth("bearer", "secret-token"), DateTimeOffset.MinValue);
    private static StatusSnapshot Snapshot(IReadOnlyList<TransportProxySummary> summaries) => new("1", null, [], [], TransportProxies: summaries);
    private static IpcAck Reply<T>(T value) => new(true, JsonSerializer.Serialize(value, IpcJson.Options));

    private static TransportProxyEditorViewModel NewEditor(Agent agent) => new(agent)
    {
        Name = "front", Host = "cdn.example", Path = "vpn", Credential = "secret-token",
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuicChoiceWaitsForCapabilityAndRejectsUnsupportedSelection(bool supported)
    {
        var agent = new QuicAgent();
        var editor = new TransportProxyEditorViewModel(agent);

        Assert.Equal(0, agent.Checks);
        var check = editor.CheckQuicSupportAsync();
        Assert.False(check.IsCompleted);
        Assert.False(editor.QuicSelectable);
        editor.TransportIndex = 2;
        Assert.Equal(0, editor.TransportIndex);

        agent.Complete.SetResult(supported);
        await check;
        await editor.CheckQuicSupportAsync();
        Assert.Equal(1, agent.Checks);
        Assert.Equal(supported, editor.QuicSelectable);
        editor.TransportIndex = 2;
        Assert.Equal(supported ? 2 : 0, editor.TransportIndex);
    }

    private sealed class QuicAgent : Agent, IQuicCapabilitySource
    {
        public TaskCompletionSource<bool?> Complete { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool? QuicSupported { get; private set; }
        public int Checks { get; private set; }

        public async Task<bool?> CheckQuicSupportAsync()
        {
            Checks++;
            QuicSupported = await Complete.Task.ConfigureAwait(false);
            return QuicSupported;
        }
    }

    private class Agent : IAgentConnection
    {
        public List<IpcCommand> Commands { get; } = [];
        public CatalogTransportProxy? Local { get; init; }
        public IReadOnlyList<TransportProxySummary> Summaries { get; set; } = [];
        public OfferedProxy? Saved { get; private set; }
        public string SaveId { get; private set; } = "";
        public ProxyFailoverPlan? Failover { get; set; }
        public bool RejectSave { get; init; }
        public bool RejectSelection { get; init; }
        public Task<IpcAck>? SelectionReply { get; set; }
        public Task<IpcAck>? ProbeReply { get; set; }
        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }
        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Commands.Add(command);
            switch (command.Op)
            {
                case IpcContract.OpProxyFailover:
                    if (command.Args.Count > 1)
                    {
                        if (RejectSelection)
                        {
                            return Task.FromResult(new IpcAck(false, "proxy-target-denied"));
                        }

                        if (command.Args[1] is "on" or "off")
                        {
                            Failover = Failover! with { Enabled = command.Args[1] == "on"
                                && Failover.Order.Any(reference => !Failover.Disabled.Contains(reference)) };
                        }
                        else if (command.Args[1] is "server" or "custom")
                        {
                            Failover = Failover! with { FollowServerOrder = command.Args[1] == "server" };
                        }
                        else
                        {
                            var updated = JsonSerializer.Deserialize<ProxyFailoverPlan>(command.Args[1], IpcJson.Options)!;
                            var enabled = command.Args.Count == 3 ? Failover?.Enabled ?? false : updated.Enabled;
                            Failover = updated with { Enabled = enabled && updated.Order.Any(reference => !updated.Disabled.Contains(reference)) };
                        }
                    }

                    return Task.FromResult(Reply(Failover));
                case IpcContract.OpListTransportProxies:
                    return Task.FromResult(Reply(Summaries));
                case IpcContract.OpGetTransportProxy:
                    return Task.FromResult(Reply(Local));
                case IpcContract.OpSaveTransportProxy:
                    SaveId = command.Args[0];
                    Saved = JsonSerializer.Deserialize<OfferedProxy>(command.Args[1], IpcJson.Options);
                    return Task.FromResult(RejectSave ? new IpcAck(false, "bad-proxy") : Reply(First));
                case IpcContract.OpSelectTransportProxy:
                    return SelectionReply ?? Task.FromResult(new IpcAck(!RejectSelection, RejectSelection ? "proxy-target-denied" : ""));
                case IpcContract.OpRemoveTransportProxy:
                    Summaries = [];
                    break;
                case IpcContract.OpProbeTransportProxyDraft:
                case IpcContract.OpProbeTransportProxy:
                    return ProbeReply ?? Task.FromResult(Reply(new TransportProxyProbeResult(TransportProxyAvailability.Available)));
            }

            return Task.FromResult(new IpcAck(true, ""));
        }
    }
}
