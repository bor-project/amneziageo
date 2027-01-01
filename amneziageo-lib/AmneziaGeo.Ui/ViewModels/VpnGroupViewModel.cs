using System.Collections.ObjectModel;
using System.Globalization;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Управляет серверами одной конфигурации.
/// </summary>
internal sealed partial class VpnGroupViewModel : ViewModelBase
{
    private readonly ConfigItemViewModel _card;
    private (string Endpoint, bool Ours, bool Connected, bool Proxy, int? Stamp,
        string? Offer, bool Gone, bool Stale, long VpnCatalogVersion)? _source;
    private VpnPriorityEntry? _active;
    private VpnPriorityEntry[] _nodes = [];
    private bool _requested;
    private bool _refreshPending;
    private long _generation;

    /// <summary>
    /// ctor
    /// </summary>
    public VpnGroupViewModel(ConfigItemViewModel card)
    {
        _card = card;
    }

    internal Func<ConfigItemViewModel, IpcCommand, Task<IpcAck?>>? Send { get; set; }
    public ObservableCollection<VpnPriorityRow> Rows { get; } = [];

    internal event Action<VpnPriorityRow>? Removing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VisibleRows))]
    private bool _expanded;

    public ObservableCollection<VpnPriorityRow>? VisibleRows => Expanded ? Rows : null;

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Error), nameof(HasError))]
    private bool _catalogFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Error), nameof(HasError))]
    private bool _nodeFallback;

    public string Error => CatalogFailed ? Loc.Instance.Get("VpnNode_Failed")
        : NodeFallback ? Loc.Instance.Get("VpnNode_Fallback") : string.Empty;

    public bool Available => Rows.Count > 1;
    public bool HasError => CatalogFailed || NodeFallback;
    public string? ActiveName => _active is null ? null : NameFor(_active);
    public bool? ActiveProtocol => _active is null ? null : Resolve(_active).IsXray;

    public string Address(string fallback)
    {
        if (_active is null)
        {
            return fallback;
        }

        var name = NameFor(_active);
        return name == _card.Name || name == _active.Host
            ? _active.DisplayAddress
            : $"{name} · {_active.DisplayAddress}";
    }

    internal CardTag CreateTag()
    {
        var caption = Loc.Instance.Get("VpnNode_Linked");
        var text = Expanded ? $"{caption} ▴" : $"{caption} ▾";
        return new CardTag(text, true, ToggleCommand);
    }

    internal string NameFor(VpnPriorityEntry node)
    {
        var alias = Resolve(node).Alias;
        return !string.IsNullOrWhiteSpace(alias) ? alias : node.Id == "original" ? _card.Name : node.Host;
    }

    private VpnPriorityEntry Resolve(VpnPriorityEntry node)
    {
        return _nodes.FirstOrDefault(one => one.Id == node.Id) ?? node;
    }

    internal void Apply(ConfigEntry entry, int? stamp = null)
    {
        var connected = entry.Status == ConnectionStatus.Connected;
        var active = connected && VpnPriorityEntry.Usable(entry.ActiveVpnNode) ? entry.ActiveVpnNode : null;
        var source = (entry.Endpoint, entry.ServerOurs, connected, entry.TransportProxyChosen, stamp,
            entry.SubscriptionOfferedRevision, entry.SubscriptionGone, entry.SubscriptionStale, entry.VpnCatalogVersion);
        var reload = _source != source
            || (active?.Id != _active?.Id && active is not null && !_nodes.Any(node => node.Id == active.Id));
        var update = active != _active;
        if (_source is { } previous && previous.Endpoint != entry.Endpoint)
        {
            _generation++;
            Reconcile([]);
        }

        _source = source;
        _active = active;
        NodeFallback = active is not null && entry.VpnNodeFallback;
        if (update)
        {
            NotifyState();
        }

        if (!_requested && active is not null)
        {
            EnsureLoaded();
        }
        else if (reload)
        {
            Refresh();
        }
    }

    internal void EnsureLoaded()
    {
        if (!_requested)
        {
            _requested = true;
            Refresh();
        }
    }

    internal void Refresh()
    {
        if (!_requested || _source is null)
        {
            return;
        }
        if (Busy)
        {
            _refreshPending = true;
            return;
        }

        var command = new IpcCommand(IpcContract.OpListVpnNodes, [_card.Name]);
        _ = SubmitAsync(command);
    }

    internal void RefreshWords()
    {
        OnPropertyChanged(nameof(Error));
        if (Available)
        {
            Reconcile(_nodes);
        }
    }

    partial void OnExpandedChanged(bool value)
    {
        _card.UpdateLinkedLabels();
    }

    [RelayCommand]
    private void Toggle()
    {
        Expanded = Available && !Expanded;
    }

    internal Task ConnectAsync(VpnPriorityRow row)
    {
        if (!Rows.Contains(row) || !row.CanConnect)
        {
            return Task.CompletedTask;
        }

        var command = new IpcCommand(IpcContract.OpSelectVpnNode, [_card.Name, row.Node.Id]);
        return SubmitAsync(command);
    }

    internal Task ChangeAsync(VpnPriorityRow row, string operation, int index)
    {
        if (index < 0 || index >= Rows.Count)
        {
            return Task.CompletedTask;
        }

        var value = index.ToString(CultureInfo.InvariantCulture);
        return ChangeAsync(row, operation, value);
    }

    internal Task ChangeAsync(VpnPriorityRow row, string operation, string value)
    {
        if (!Rows.Contains(row))
        {
            return Task.CompletedTask;
        }

        var command = new IpcCommand(operation, [_card.Name, row.Node.Id, value]);
        return SubmitAsync(command);
    }

    private async Task SubmitAsync(IpcCommand command)
    {
        if (Busy || Send is not { } send)
        {
            return;
        }

        Busy = true;
        var generation = _generation;
        try
        {
            var reading = command.Op == IpcContract.OpListVpnNodes;
            var ack = await send(_card, command);
            if (generation != _generation || reading && _refreshPending)
            {
                return;
            }

            var nodes = ack is { Ok: true } ? TransportProxyWords.Read<VpnPriorityEntry[]>(ack) : null;
            var rejected = nodes is null && !reading;
            if (rejected)
            {
                var reload = new IpcCommand(IpcContract.OpListVpnNodes, [_card.Name]);
                var latest = await send(_card, reload);
                if (generation != _generation)
                {
                    return;
                }
                nodes = latest is { Ok: true } ? TransportProxyWords.Read<VpnPriorityEntry[]>(latest) : null;
            }

            var valid = nodes is { Length: > 0 and <= 129 } && nodes.All(VpnPriorityEntry.Usable)
                && nodes.Select(one => one.Id).Distinct(StringComparer.Ordinal).Count() == nodes.Length;
            if (nodes is not null)
            {
                var current = valid && nodes.Length > 1 ? nodes : [];
                if (!_nodes.SequenceEqual(current))
                {
                    Reconcile(current);
                }
            }

            CatalogFailed = rejected || (!valid && Available);
        }
        finally
        {
            Busy = false;
            if (_refreshPending)
            {
                _refreshPending = false;
                Refresh();
            }
        }
    }

    private void Reconcile(VpnPriorityEntry[] nodes)
    {
        _nodes = nodes;
        var choices = new List<TunnelSlotChoice>(nodes.Length);
        for (var index = 0; index < nodes.Length; index++)
        {
            var slot = index + TunnelRoles.Lead;
            var text = FleetConfigItemViewModel.Word(slot);
            var choice = new TunnelSlotChoice(slot, text);
            choices.Add(choice);
        }

        var retained = nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        for (var index = Rows.Count - 1; index >= 0; index--)
        {
            var row = Rows[index];
            if (!retained.Contains(row.Node.Id))
            {
                Removing?.Invoke(row);
                Rows.RemoveAt(index);
            }
        }

        var existing = Rows.ToDictionary(row => row.Node.Id);
        var order = nodes.OrderBy(node => node.DisplayOrder);
        var position = 0;
        foreach (var node in order)
        {
            var priority = Array.IndexOf(nodes, node);
            var row = existing.GetValueOrDefault(node.Id) ?? new VpnPriorityRow(this, node);
            row.Update(node, choices, priority, position);
            var old = Rows.IndexOf(row);
            if (old < 0)
            {
                Rows.Insert(position, row);
            }
            else if (position != old)
            {
                Rows.Move(old, position);
            }
            position++;
        }

        if (!Available)
        {
            Expanded = false;
        }
        NotifyState();
    }

    private void NotifyState()
    {
        foreach (var row in Rows)
        {
            row.IsActive = _active?.Id == row.Node.Id;
        }

        OnPropertyChanged(nameof(Available));
        _card.UpdateLinkedLabels();
    }
}
