using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Buckets, add methods, export forms, new-list methods and connection areas are picked from lists: each row sets
/// its state, and a cleared pick keeps the one before.
/// </summary>
public sealed class RoutingPickListsTests
{
    [Fact]
    public void TheBucketRow_ShowsItsBucket()
    {
        var editor = new RoutingListEditorViewModel(new Silent());

        editor.RoleIndex = 2;
        editor.RoleIndex = -1;

        Assert.Equal("block", editor.SelectedRole);
        Assert.Same(editor.BlockRules, editor.Rules);
        Assert.Equal(2, editor.RoleIndex);
    }

    [Fact]
    public void TheApplicationRow_TakesApplications()
    {
        var editor = new RoutingListEditorViewModel(new Silent());

        editor.AddMethodIndex = 1;
        editor.AddMethodIndex = -1;

        Assert.True(editor.IsAppMethod);
        Assert.Equal(1, editor.AddMethodIndex);
    }

    [Fact]
    public void TheTextRow_ShowsTheText()
    {
        var editor = new RoutingListEditorViewModel(new Silent());

        editor.TransferIndex = 1;
        editor.TransferIndex = -1;

        Assert.True(editor.IsTransferText);
        Assert.Equal(1, editor.TransferIndex);
    }

    [Fact]
    public void AddingAList_OpensThePresetFormUnderTheList()
    {
        var routing = Routing();

        routing.BeginAddListCommand.Execute(null);

        Assert.True(routing.ShowImportMethods);
        Assert.True(routing.ShowImportPresets);
        Assert.False(routing.ShowImportEditor);
        Assert.True(routing.IsImportPresets);
        Assert.Equal("Closed", routing.SelectedTemplate?.Preset?.Key);
    }

    [Fact]
    public void ReturningFromManualEntrySelectsTheDesktopPreset()
    {
        var routing = Routing();
        routing.BeginAddListCommand.Execute(null);
        routing.SelectedTemplate = routing.Templates.Single(row => row.Method == RoutingImportMethod.Manual);

        routing.EnterPresets();

        Assert.Equal("Closed", routing.SelectedTemplate?.Preset?.Key);
    }

    [Fact]
    public void TheManualRow_PutsTheEditorUnderTheList()
    {
        var routing = Routing();
        routing.BeginAddListCommand.Execute(null);

        routing.SelectedTemplate = routing.Templates.Single(row => row.Method == RoutingImportMethod.Manual);

        Assert.True(routing.ShowImportMethods);
        Assert.True(routing.ShowImportEditor);
        Assert.False(routing.ShowImportPresets);
        Assert.True(routing.ShowSaveButton);
    }

    [Fact]
    public void TheImportRow_ShowsItsButtonsAlone()
    {
        var routing = Routing();
        routing.BeginAddListCommand.Execute(null);

        routing.SelectedTemplate = routing.Templates.Single(row => row.Method == RoutingImportMethod.External);

        Assert.True(routing.IsImportExternal);
        Assert.True(routing.ShowImportMethods);
        Assert.False(routing.ShowImportPresets);
        Assert.False(routing.ShowImportEditor);
    }

    [Fact]
    public async Task ThePickedPreset_FillsADraftWithoutTheList()
    {
        var routing = Routing();
        routing.BeginAddListCommand.Execute(null);

        await routing.ApplyPresetCommand.ExecuteAsync(routing.SelectedTemplate);

        Assert.True(routing.IsImportDraft);
        Assert.True(routing.ShowImportEditor);
        Assert.False(routing.ShowImportMethods);
        Assert.Equal(RoutingDefaults.Unavailable, routing.RoutingEditor!.ProxyRules);
    }

    [Fact]
    public async Task ManuallySelectedAppsSurviveSaveAndReopen()
    {
        using var agent = new Silent();
        var preferences = new UiPreferences();
        var host = new MainWindowViewModel(agent, preferences);
        var routing = host.Routing;
        routing.BeginAddListCommand.Execute(null);
        var apps = routing.Templates.Single(row => row.Preset?.Key == "Apps");
        routing.SelectedTemplate = apps;
        routing.EnterPresets();
        Assert.Same(apps, routing.SelectedTemplate);

        await routing.ApplyPresetCommand.ExecuteAsync(routing.SelectedTemplate);
        await routing.SaveSectionCommand.ExecuteAsync(null);

        Assert.False(routing.IsCreatingSectionRouting);
        var reopened = new MainWindowViewModel(agent, preferences);
        var card = new RoutingListSummaryViewModel { Id = 7, Name = apps.Name };
        reopened.Routing.RoutingLists.Add(card);
        reopened.Routing.OpenCardCommand.Execute(card);
        Assert.Equal(RoutingDefaults.UnavailableApps, reopened.Routing.RoutingEditor!.ProxyRules);
        Assert.False(reopened.Routing.IsEditDirty);

        routing.BeginAddListCommand.Execute(null);
        Assert.Equal("Closed", routing.SelectedTemplate?.Preset?.Key);
    }

    [Fact]
    public void BackFromThePresetForm_LeavesTheNewList()
    {
        var routing = Routing();
        routing.BeginAddListCommand.Execute(null);

        Assert.True(routing.TryNavigateBack());

        Assert.False(routing.IsSectionImport);
    }

    [Fact]
    public void TheAreaRow_ShowsItsArea()
    {
        var connections = new ConnectionsViewModel(new Silent());

        connections.ShareTabIndex = 2;
        connections.ShareTabIndex = -1;

        Assert.Equal(2, connections.ShareTabIndex);
        Assert.Equal(OperatingSystem.IsWindows() || OperatingSystem.IsLinux(), connections.IsWifiTab);
    }

    private static RoutingViewModel Routing() => new MainWindowViewModel(new Silent(), new UiPreferences()).Routing;

    private sealed class Silent : IAgentConnection
    {
        private string _rules = string.Empty;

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

        public void Start()
        {
        }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            var message = string.Empty;
            if (command.Op == IpcContract.OpSaveRoutingList)
            {
                var rules = command.Args.Skip(2);
                _rules = string.Join('\n', rules);
                message = "7";
            }
            else if (command.Op == IpcContract.OpGetRoutingList)
            {
                message = _rules;
            }

            var result = new IpcAck(true, message);
            return Task.FromResult(result);
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose()
        {
        }
    }
}
