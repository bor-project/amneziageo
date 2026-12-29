using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigViewModel
{
    [ObservableProperty]
    private ServerRoutesViewModel? _serverRoutes;
    private int _routeRead;

    public bool IsSectionRoutes =>
        !IsCreatingSectionConfig && OpenConfig is not null && ManageSection == ConfigSection.Routes;

    [RelayCommand]
    private void OpenServerRoutes()
    {
        if (OpenConfig is null)
        {
            return;
        }

        ManageSection = ConfigSection.Routes;
        UpdateServerRoutes();
    }

    partial void OnManageSectionChanged(ConfigSection value)
    {
        if (value != ConfigSection.Routes)
        {
            LeaveServerRoutes();
        }
    }

    private void LeaveServerRoutes()
    {
        _routeRead++;
        ServerRoutes = null;
    }

    private void UpdateServerRoutes()
    {
        if (!IsSectionRoutes || OpenConfig is not { } config)
        {
            return;
        }

        var entry = _transportEntries.GetValueOrDefault(config);
        var revision = entry?.ServerRouteRevision;
        var local = entry is { UseRouting: true } or { ServerListsOnly: true };
        if (ServerRoutes is { } current && current.Profile == config && current.Revision == revision)
        {
            current.SetRouting(local);
            return;
        }

        var page = new ServerRoutesViewModel(config, revision, local, RetryRoutesAsync);
        ServerRoutes = page;
        _ = ReadServerRoutesAsync(page, config, false);
    }

    private Task RetryRoutesAsync()
    {
        if (IsSectionRoutes && OpenConfig is { } config && ServerRoutes is { } page)
        {
            return ReadServerRoutesAsync(page, config, true);
        }
        return Task.CompletedTask;
    }

    private async Task ReadServerRoutesAsync(
        ServerRoutesViewModel page,
        string config,
        bool retry)
    {
        var request = ++_routeRead;
        page.Begin();
        var args = retry ? new[] { config, "routes" } : [config];
        var command = new IpcCommand(IpcContract.OpServerOffer, args);
        var ack = await Ask(command, raw: true);
        if (request != _routeRead || OpenConfig != config || !IsSectionRoutes)
        {
            return;
        }

        if (ack is { Ok: true })
        {
            var (name, offer) = OfferReply.Parse(ack.Message);
            if (name == config)
            {
                page.Display(offer.Routes);
                return;
            }
        }

        var failed = OfferedRoutes.Waiting(failed: true);
        page.Display(failed);
    }
}
