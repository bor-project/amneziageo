using System.Globalization;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed record VpnPriorityRow(
    VpnPriorityEntry Node,
    TunnelSlotChoice Slot,
    IReadOnlyList<TunnelSlotChoice> Choices,
    IAsyncRelayCommand<int> SetSlotCommand,
    bool IsActive)
{
    public string Address => Node.DisplayAddress;
    public bool IsPrimary => Slot.Slot == TunnelRoles.Lead;
}

internal partial class ConfigViewModel
{
    private bool _multiServer;
    private (string? Name, string? Endpoint, bool Ours, bool Connected) _prioritySource;
    private long _priorityRequest;
    private string? _activeVpnNodeId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasVpnPriorities))]
    private IReadOnlyList<VpnPriorityRow> _vpnPriorities = [];

    [ObservableProperty]
    private bool _vpnPriorityBusy;

    [ObservableProperty]
    private bool _vpnPriorityFailed;

    public bool HasVpnPriorities => VpnPriorities.Count > 1;

    private void RefreshVpnPriorities(bool force = false)
    {
        var name = _multiServer ? null : OpenConfig;
        _transportEntries.TryGetValue(name ?? string.Empty, out var item);
        var connected = item?.Status == ConnectionStatus.Connected;
        var source = (name, item?.Endpoint, item?.ServerOurs == true, connected);
        var activeNode = connected ? item?.ActiveVpnNode?.Id : null;
        if (_activeVpnNodeId != activeNode)
        {
            _activeVpnNodeId = activeNode;
            VpnPriorities = VpnPriorities.Select(row => row with { IsActive = row.Node.Id == activeNode }).ToArray();
        }

        if (!force && source == _prioritySource)
        {
            return;
        }

        if (_prioritySource.Name != name || _prioritySource.Endpoint != item?.Endpoint)
        {
            VpnPriorities = [];
        }

        _prioritySource = source;
        var request = ++_priorityRequest;
        VpnPriorityFailed = false;
        if (name is null)
        {
            VpnPriorityBusy = false;
            return;
        }

        _ = ReadVpnPrioritiesAsync(name, request);
    }

    private async Task ReadVpnPrioritiesAsync(string name, long request, string? id = null, int index = 0)
    {
        VpnPriorityBusy = true;
        var command = id is null
            ? new IpcCommand(IpcContract.OpListVpnNodes, [name])
            : new IpcCommand(IpcContract.OpPrioritizeVpnNode, [name, id, index.ToString(CultureInfo.InvariantCulture)]);
        var ack = await Ask(command);
        if (request != _priorityRequest)
        {
            return;
        }

        var nodes = ack is { Ok: true, Message.Length: > 0 } ? TransportProxyWords.Read<VpnPriorityEntry[]>(ack) : null;
        if (id is not null && nodes is null)
        {
            await ReadVpnPrioritiesAsync(name, request);
            if (_priorityRequest == request)
            {
                VpnPriorityFailed = true;
            }

            return;
        }

        VpnPriorityBusy = false;
        VpnPriorityFailed = false;
        if (nodes is not { Length: > 1 and <= 129 } || !nodes.All(VpnPriorityEntry.Usable)
            || nodes.Select(node => node.Id).Distinct(StringComparer.Ordinal).Count() != nodes.Length)
        {
            VpnPriorities = [];
            return;
        }

        var choices = Enumerable.Range(TunnelRoles.Lead, nodes.Length)
            .Select(slot => new TunnelSlotChoice(slot, FleetConfigItemViewModel.Word(slot))).ToArray();
        VpnPriorities = nodes.Select((node, at) =>
        {
            var setSlot = new AsyncRelayCommand<int>(slot =>
            {
                var target = slot - TunnelRoles.Lead;
                if (request != _priorityRequest || VpnPriorityBusy || at == target || target < 0 || target >= nodes.Length)
                {
                    return Task.CompletedTask;
                }

                return ReadVpnPrioritiesAsync(name, ++_priorityRequest, node.Id, target);
            });
            return new VpnPriorityRow(node, choices[at], choices, setSlot, node.Id == _activeVpnNodeId);
        }).ToArray();
    }
}
