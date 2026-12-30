using AmneziaGeo.Ipc;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigViewModel
{
    private bool _multiServer;

    private void RefreshVpnPriorities()
    {
        foreach (var card in Configs)
        {
            card.Linked.Refresh();
        }
    }

    private Task<IpcAck?> AskVpnAsync(ConfigItemViewModel card, IpcCommand command)
    {
        if (!Configs.Contains(card) || card.Name != command.Args[0])
        {
            return Task.FromResult<IpcAck?>(null);
        }

        return Ask(command);
    }
}
