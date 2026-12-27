using System.ComponentModel;
using System.Globalization;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.Fleet;

/// <summary>
/// Главный экран, пока машина держит несколько туннелей: шапка ведёт выбранный сервер, а карточки - каждая
/// свой.
/// </summary>
internal sealed partial class FleetConnectionViewModel : ConnectionViewModel
{
    private readonly IAgentConnection _link;
    private readonly MainWindowViewModel _shell;

    // Кто был основным до замера, кого он занял и с какой ролью взял.
    private (string Name, int Slot) _lent = (string.Empty, TunnelRoles.Aside);

    /// <summary>
    /// ctor
    /// </summary>
    public FleetConnectionViewModel(MainWindowViewModel host, IAgentConnection connection, UiPreferences prefs)
        : base(host, connection, prefs)
    {
        _link = connection;
        _shell = host;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLinkStatus))]
    [NotifyPropertyChangedFor(nameof(ShowLinkSpeed))]
    private bool _multiServer;

    [ObservableProperty]
    private string _primary = string.Empty;

    /// <summary>
    /// Заперты ли места: пока замер держит машину, их не двигают.
    /// </summary>
    [ObservableProperty]
    private bool _rolesLocked;

    /// <summary>
    /// Стоит ли в наборе один сервер.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLinkStatus))]
    [NotifyPropertyChangedFor(nameof(ShowLinkSpeed))]
    private bool _solo = true;

    /// <summary>
    /// В режиме выбор только выбирает, а с одним сервером ведёт его.
    /// </summary>
    protected override bool MovesWithSelection => !MultiServer || Solo;

    /// <inheritdoc/>
    protected override bool KeepsAsked => MultiServer;

    /// <summary>
    /// Числа туннеля в режиме стоят на строке своего сервера, а с одним сервером - под кнопкой.
    /// </summary>
    public override bool ShowLinkStatus => (!MultiServer || Solo) && base.ShowLinkStatus;

    /// <inheritdoc/>
    public override void Apply(StatusSnapshot snapshot)
    {
        // Режим читается до шапки: по нему карточки берут состояние из снимка, а не с кнопки.
        MultiServer = snapshot.MultiServer;
        Solo = _shell.FleetSolo;
        Primary = snapshot.Fleet?.Primary ?? string.Empty;
        base.Apply(snapshot);
    }

    protected override string ReadActiveVpn(StatusSnapshot snapshot)
    {
        if (!snapshot.MultiServer)
        {
            return base.ReadActiveVpn(snapshot);
        }

        if (_shell.ShowHomeFleet || snapshot.Fleet is not { Carrier.Length: > 0 } fleet
            || !fleet.Servers.Any(server => server.Slot > TunnelRoles.Lead))
        {
            return string.Empty;
        }

        var connected = snapshot.Configs.Any(entry => entry.Name == fleet.Carrier && entry.Status == ConnectionStatus.Connected);
        return connected ? fleet.Carrier : string.Empty;
    }

    /// <inheritdoc/>
    protected override void PushCardPower()
    {
        // В режиме каждая карточка показывает свой туннель, и состояние ей приносит снимок.
        if (!MultiServer)
        {
            base.PushCardPower();
        }
    }

    /// <inheritdoc/>
    protected override bool CanDialConfig(ConfigItemViewModel? item)
    {
        // Кнопка карточки в режиме ждёт только агента: серверы поднимаются и падают порознь.
        return MultiServer ? item?.Profile.CanConnect == true && IsConnected : base.CanDialConfig(item);
    }

    /// <inheritdoc/>
    protected override async Task ConnectConfig(ConfigItemViewModel? item)
    {
        if (!MultiServer)
        {
            await base.ConnectConfig(item);
            return;
        }

        if (item is null)
        {
            return;
        }

        // Карточка водит свой сервер и только его: живые туннели остальных остаются стоять.
        await DialAsync(item);
    }

    /// <inheritdoc/>
    protected override async Task ToggleConnection()
    {
        if (!MultiServer)
        {
            await base.ToggleConnection();
            return;
        }

        // Кнопка в шапке - рубильник машины: снимает весь набор разом и поднимает его тем же составом.
        // Отдельный сервер водит его карточка.
        MarkSet(!ConnectionRequested);
        await base.ToggleConnection();
    }

    // Ход рубильника виден на карточках сразу: снимок дойдёт до них позже команды. Снимаются те, что стоят,
    // поднимаются те, которыми набор помнит себя.
    private void MarkSet(bool up)
    {
        var catalogue = _shell.ConfigFleet;
        if (catalogue is null)
        {
            return;
        }

        foreach (var row in catalogue.Configs)
        {
            if (row is not FleetConfigItemViewModel card)
            {
                continue;
            }

            var standing = card.Status is ConnectionStatus.Connected or ConnectionStatus.Connecting;
            if (up && catalogue.Resume.Contains(card.Name, StringComparer.Ordinal))
            {
                card.Mark(ConnectionStatus.Connecting);
            }
            else if (!up && standing)
            {
                card.Mark(ConnectionStatus.Disconnecting);
            }
        }
    }

    // Поднимает или снимает один сервер, ведя на время команды и карточку, и шапку.
    private Task DialAsync(ConfigItemViewModel item) =>
        DialAsync(item, item.Status is not (ConnectionStatus.Connected or ConnectionStatus.Connecting));

    /// <summary>
    /// Ставит сервер в набор или снимает с него, ведя на время команды и карточку, и шапку.
    /// </summary>
    internal async Task DialAsync(ConfigItemViewModel item, bool raise)
    {
        if (raise && !item.Profile.CanConnect)
        {
            return;
        }

        var going = raise ? ConnectionStatus.Connecting : ConnectionStatus.Disconnecting;
        var back = raise ? ConnectionStatus.Disconnected : ConnectionStatus.Connected;
        var card = item as FleetConfigItemViewModel;
        card?.Mark(going);
        Head(item, raise, going);
        ToggleInFlight = true;
        try
        {
            var ack = await _link.SendCommandAsync(new IpcCommand(raise ? FleetOps.Connect : FleetOps.Disconnect, [item.Name]));
            if (ack.Ok)
            {
                return;
            }

            card?.Settle(back);
            Head(item, !raise, back);
            if (raise && OwnedByOtherAck(ack))
            {
                RequestTakeover();
                return;
            }

            ShowNotice(FleetNotice.Of(ack));
        }
        finally
        {
            // Карточку снимку не возвращаем: она держит своё состояние, пока снимок не узнает о команде.
            ToggleInFlight = false;
        }
    }

    // Шапка отвечает за выбранный сервер, поэтому его команда ведёт и её.
    private void Head(ConfigItemViewModel item, bool active, string status)
    {
        if (!string.Equals(item.Name, ActiveConfig?.Name, StringComparison.Ordinal))
        {
            return;
        }

        IsTunnelActive = active;
        BoundStatus = status;
    }

    /// <inheritdoc/>
    protected override async Task MoveTunnelAsync(ConfigItemViewModel row)
    {
        if (!row.Profile.CanConnect)
        {
            return;
        }

        if (!MultiServer)
        {
            await base.MoveTunnelAsync(row);
            return;
        }

        ActiveConfig = row;
        foreach (var card in Standing(row.Name))
        {
            var ack = await _link.SendCommandAsync(new IpcCommand(FleetOps.Disconnect, [card.Name]));
            if (!ack.Ok)
            {
                ShowNotice(FleetNotice.Of(ack));
                return;
            }

            if (!await WaitForDisconnectAsync(card.Name, fleetMember: true))
            {
                return;
            }
        }

        await DialAsync(row);
    }

    // Поднятые серверы набора, кроме названного.
    private List<FleetConfigItemViewModel> Standing(string name)
    {
        var catalogue = _shell.ConfigFleet;
        if (catalogue is null)
        {
            return [];
        }

        return [.. catalogue.Standing.Where(card => !string.Equals(card.Name, name, StringComparison.Ordinal))];
    }

    /// <inheritdoc/>
    internal override Task<bool> EnsureDisconnectedAsync(string name)
    {
        // Снесённый сервер агент убирает из набора сам, а шапка тут ведёт весь набор, и трогать его ради одной
        // конфигурации нельзя.
        return MultiServer ? Task.FromResult(true) : base.EnsureDisconnectedAsync(name);
    }

    /// <inheritdoc/>
    public override async Task ReconnectLiveAsync(ConfigItemViewModel item)
    {
        if (!MultiServer)
        {
            await base.ReconnectLiveAsync(item);
            return;
        }

        // Правка транспорта доходит до туннеля новым подъёмом, и карточка поднимает свой сервер.
        if (item.Status is not (ConnectionStatus.Connected or ConnectionStatus.Connecting))
        {
            return;
        }

        var ack = await _link.SendCommandAsync(new IpcCommand(FleetOps.Disconnect, [item.Name]));
        if (!ack.Ok)
        {
            ShowNotice(FleetNotice.Of(ack));
            return;
        }

        if (!await WaitForDisconnectAsync(item.Name, fleetMember: true))
        {
            return;
        }

        ack = await _link.SendCommandAsync(new IpcCommand(FleetOps.Connect, [item.Name]));
        if (!ack.Ok)
        {
            ShowNotice(FleetNotice.Of(ack));
        }
    }

    /// <summary>
    /// Отдаёт машину выбранному серверу на время замера.
    /// </summary>
    internal async Task TakePrimaryAsync()
    {
        if (!MultiServer || ActiveConfig is not { } row || string.Equals(row.Name, Primary, StringComparison.Ordinal))
        {
            return;
        }

        // Где сервер стоял, читается до запроса: ответ на него уже переставляет цепочку.
        var lent = (row.Name, row is FleetConfigItemViewModel card ? card.Slot : TunnelRoles.Lead);
        var ack = await _link.SendCommandAsync(new IpcCommand(FleetOps.SetPrimary, [row.Name]));
        if (!ack.Ok)
        {
            ShowNotice(FleetNotice.Of(ack));
            return;
        }

        _lent = lent;
    }

    /// <summary>
    /// Возвращает машину тому, кто был основным до замера.
    /// </summary>
    internal async Task ReturnPrimaryAsync()
    {
        var lent = _lent;
        _lent = (string.Empty, TunnelRoles.Aside);
        if (lent.Name.Length == 0)
        {
            return;
        }

        // Занятый встаёт на своё место, и цепочка за ним смыкается как была.
        var ack = await _link.SendCommandAsync(new IpcCommand(FleetOps.SetSlot,
            [lent.Name, lent.Slot.ToString(CultureInfo.InvariantCulture)]));
        if (!ack.Ok)
        {
            ShowNotice(FleetNotice.Of(ack));
        }
    }

    partial void OnMultiServerChanged(bool value)
    {
        ConnectConfigCommand.NotifyCanExecuteChanged();
    }

    partial void OnRolesLockedChanged(bool value)
    {
        _shell.ConfigFleet?.NotifyRoleGate();
    }
}
