using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Fleet;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Представляет доступный сервер и его место в группе.
/// </summary>
internal sealed partial class VpnPriorityRow : ViewModelBase
{
    private readonly VpnGroupViewModel _group;
    private int _position;

    /// <summary>
    /// ctor
    /// </summary>
    public VpnPriorityRow(VpnGroupViewModel group, VpnPriorityEntry node)
    {
        _group = group;
        Node = node;
    }

    public VpnPriorityEntry Node { get; private set; }
    public IReadOnlyList<TunnelSlotChoice> Choices { get; private set; } = [];
    public TunnelSlotChoice Slot { get; private set; } = null!;
    public string Name => _group.NameFor(Node);
    public string Address => Node.DisplayAddress;
    public bool IsPrimary => Slot.Slot == TunnelRoles.Lead;
    public bool CanConnect => !IsActive && Node.CanSelect;
    public string SwitchCaption
    {
        get
        {
            var key = IsActive ? "VpnNode_Used" : Node.CanSelect ? "VpnNode_Select" : "VpnNode_Unavailable";
            return Loc.Instance.Get(key);
        }
    }
    public bool CanMoveUp => _position > 0;
    public bool CanMoveDown => _position + 1 < Choices.Count;
    public IReadOnlyList<CardTag> Tags { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConnect))]
    [NotifyPropertyChangedFor(nameof(SwitchCaption))]
    private bool _isActive;

    [ObservableProperty]
    private bool _editing;

    [ObservableProperty]
    private bool _moving;

    [ObservableProperty]
    private string _alias = string.Empty;

    internal void Update(
        VpnPriorityEntry node,
        IReadOnlyList<TunnelSlotChoice> choices,
        int priority,
        int position)
    {
        Node = node;
        Choices = choices;
        Slot = choices[priority];
        _position = position;
        var tag = ConfigItemViewModel.BuildProfileTag(node.IsXray);
        Tags = [tag];
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private Task SetSlot(int slot)
    {
        if (slot == Slot.Slot)
        {
            return Task.CompletedTask;
        }

        var index = slot - TunnelRoles.Lead;
        return _group.ChangeAsync(this, IpcContract.OpPrioritizeVpnNode, index);
    }

    [RelayCommand]
    private Task Connect()
    {
        return _group.ConnectAsync(this);
    }

    [RelayCommand]
    private void Edit()
    {
        Moving = false;
        Alias = Node.Alias ?? string.Empty;
        Editing = !Editing;
    }

    [RelayCommand]
    private async Task Save()
    {
        if (_group.Busy)
        {
            return;
        }

        var name = Alias.Trim();
        await _group.ChangeAsync(this, IpcContract.OpRenameVpnNode, name);
        if (!_group.HasError)
        {
            Editing = false;
        }
    }

    [RelayCommand]
    private void Move()
    {
        Editing = false;
        Moving = !Moving;
    }

    [RelayCommand]
    private Task MoveUp()
    {
        var index = _position - 1;
        return _group.ChangeAsync(this, IpcContract.OpMoveVpnNode, index);
    }

    [RelayCommand]
    private Task MoveDown()
    {
        var index = _position + 1;
        return _group.ChangeAsync(this, IpcContract.OpMoveVpnNode, index);
    }
}
