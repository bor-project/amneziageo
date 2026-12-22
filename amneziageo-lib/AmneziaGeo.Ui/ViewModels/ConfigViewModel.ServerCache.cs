using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigViewModel
{
    [ObservableProperty]
    private string _configCacheResetStatus = string.Empty;

    [ObservableProperty]
    private bool _configCacheResetFailed;

    [RelayCommand]
    private async Task ResetHelloCache()
    {
        if (OpenConfig is not { } config)
        {
            return;
        }

        ConfigCacheResetStatus = string.Empty;
        var ack = await Ask(new IpcCommand(IpcContract.OpResetHelloCache, [config])).ConfigureAwait(true);
        if (!string.Equals(OpenConfig, config, StringComparison.Ordinal))
        {
            return;
        }

        ConfigCacheResetFailed = ack is not { Ok: true };
        if (!ConfigCacheResetFailed)
        {
            RefreshVpnPriorities(force: true);
        }
        ConfigCacheResetStatus = Loc.Instance.Get(ConfigCacheResetFailed ? "Main_ServerCacheResetFailed" : "Main_ServerCacheResetDone");
    }
}
