using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Карточка конфигурации.
/// </summary>
internal sealed partial class CatalogCard : UserControl
{
    public static readonly StyledProperty<ICommand?> OpenCommandProperty =
        AvaloniaProperty.Register<CatalogCard, ICommand?>(nameof(OpenCommand));

    public static readonly StyledProperty<ICommand?> ConnectCommandProperty =
        AvaloniaProperty.Register<CatalogCard, ICommand?>(nameof(ConnectCommand));

    public static readonly StyledProperty<ICommand?> RefreshSubscriptionCommandProperty =
        AvaloniaProperty.Register<CatalogCard, ICommand?>(nameof(RefreshSubscriptionCommand));

    public static readonly StyledProperty<ICommand?> DropCommandProperty =
        AvaloniaProperty.Register<CatalogCard, ICommand?>(nameof(DropCommand));

    public static readonly StyledProperty<ICommand?> PickCommandProperty =
        AvaloniaProperty.Register<CatalogCard, ICommand?>(nameof(PickCommand));

    public static readonly StyledProperty<object?> ExtrasProperty =
        AvaloniaProperty.Register<CatalogCard, object?>(nameof(Extras));

    public static readonly StyledProperty<ActionSheetViewModel?> SheetProperty =
        AvaloniaProperty.Register<CatalogCard, ActionSheetViewModel?>(nameof(Sheet));

    // Удержание центральной кнопки, открывающее меню карточки.
    private static readonly TimeSpan MenuHold = TimeSpan.FromMilliseconds(600);

    private readonly ListReorder<ConfigItemViewModel> _reorder;

    private readonly DispatcherTimer _press;

    private bool _entered;

    private bool _holding;

    private bool _menued;

    private bool _focusPending;

    private VpnGroupViewModel? _linked;

    /// <summary>
    /// ctor
    /// </summary>
    public CatalogCard()
    {
        InitializeComponent();
        _press = new DispatcherTimer { Interval = MenuHold };
        _press.Tick += OnPressHeld;

        // Тело карточки берёт фокус там, где по ней ходят клавишами: оно - вход в её контролы.
        FacePart.Focusable = UiPlatform.WalksFocus;
        _reorder = new ListReorder<ConfigItemViewModel>(this, FacePart, MovePart, FooterPart, MoveFramePart, ReorderPart,
            () => (DataContext as ConfigItemViewModel)?.Name ?? string.Empty, () => Sheet, ConnectPart, RefreshPart);
        NodesPart.ContainerPrepared += (_, _) => ScheduleNodeFocus();
        ApplyStopFocus();

        // Тоннельно: жест читается раньше, чем его возьмёт кнопка карточки.
        AddHandler(PointerPressedEvent, OnCardPressed, RoutingStrategies.Tunnel);
        GotFocus += OnCardGotFocus;

        AddHandler(KeyDownEvent, OnCardKeyDown, RoutingStrategies.Tunnel);
        if (UiPlatform.WalksFocus)
        {
            AddHandler(KeyUpEvent, OnCardKeyUp, RoutingStrategies.Tunnel);
            LostFocus += OnCardLostFocus;
            ProfileAction.ActionButton.LostFocus += OnActionLostFocus;
        }
    }

    /// <summary>
    /// Команда кнопки «Настройки».
    /// </summary>
    public ICommand? OpenCommand
    {
        get => GetValue(OpenCommandProperty);
        set => SetValue(OpenCommandProperty, value);
    }

    /// <summary>
    /// Команда кнопки «Подключиться».
    /// </summary>
    public ICommand? ConnectCommand
    {
        get => GetValue(ConnectCommandProperty);
        set => SetValue(ConnectCommandProperty, value);
    }

    /// <summary>
    /// Команда, перечитывающая подписку, которой пришла конфигурация.
    /// </summary>
    public ICommand? RefreshSubscriptionCommand
    {
        get => GetValue(RefreshSubscriptionCommandProperty);
        set => SetValue(RefreshSubscriptionCommandProperty, value);
    }

    /// <summary>
    /// Команда, принимающая новый порядок карточек.
    /// </summary>
    public ICommand? DropCommand
    {
        get => GetValue(DropCommandProperty);
        set => SetValue(DropCommandProperty, value);
    }

    /// <summary>
    /// Команда, отмечающая карточку выбранной в каталоге.
    /// </summary>
    public ICommand? PickCommand
    {
        get => GetValue(PickCommandProperty);
        set => SetValue(PickCommandProperty, value);
    }

    /// <summary>
    /// Набор способов оболочки: им выносится меню карточки.
    /// </summary>
    /// <summary>
    /// Что карточка показывает сверх общего: режим ставит сюда своё, у машины с одним туннелем пусто.
    /// </summary>
    public object? Extras
    {
        get => GetValue(ExtrasProperty);
        set => SetValue(ExtrasProperty, value);
    }

    /// <summary>
    /// Шторка действий карточки.
    /// </summary>
    public ActionSheetViewModel? Sheet
    {
        get => GetValue(SheetProperty);
        set => SetValue(SheetProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _reorder.Attach();
        LoadNodes();
        Dispatcher.UIThread.Post(ApplyStopFocus, DispatcherPriority.Loaded);
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _press.Stop();
        _holding = false;
        _reorder.Detach();
        WatchNodes(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_reorder is null)
        {
            return;
        }

        if (change.Property == DataContextProperty)
        {
            _reorder.Refresh();
            if (IsLoaded)
            {
                LoadNodes();
            }
        }

        if (change.Property == DropCommandProperty)
        {
            _reorder.Dropped = DropCommand;
        }
    }

    private void LoadNodes()
    {
        var group = (DataContext as ConfigItemViewModel)?.Linked;
        if (UiPlatform.WalksFocus)
        {
            WatchNodes(group);
        }

        group?.EnsureLoaded();
    }

    private void WatchNodes(VpnGroupViewModel? group)
    {
        if (_linked == group)
        {
            return;
        }

        if (_linked is not null)
        {
            _linked.Removing -= OnNodeRemoving;
        }

        _linked = group;
        if (group is not null)
        {
            group.Removing += OnNodeRemoving;
        }
    }

    private void OnCardPressed(object? sender, PointerPressedEventArgs e)
    {
        Pick();
    }

    private void OnCardGotFocus(object? sender, FocusChangedEventArgs e)
    {
        Pick();
    }

    // Карточка, по которой кликнули или в которую вошёл фокус, становится выбранной в каталоге.
    private void Pick()
    {
        if (DataContext is { } item && PickCommand?.CanExecute(item) == true)
        {
            PickCommand.Execute(item);
        }
    }

    // Центральная кнопка вводит пульт в карточку, стрелки водят по её контролам, «назад» выводит; пока пульт
    // внутри, стрелка не уходит на соседнюю карточку.
    private void OnCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (_reorder.HandleKey(e))
        {
            return;
        }

        // Клавиша меню выносит те же действия, что и удержание.
        if (e.Key is Key.Apps || (e.Key is Key.F10 && e.KeyModifiers.HasFlag(KeyModifiers.Shift)))
        {
            e.Handled = _reorder.ShowMenu();
            return;
        }

        if (!UiPlatform.WalksFocus)
        {
            return;
        }

        if (e.Key is Key.Enter or Key.Space && !_entered)
        {
            if (!_holding)
            {
                _holding = true;
                _menued = false;
                _press.Start();
            }

            e.Handled = true;
            return;
        }

        if (!_entered)
        {
            return;
        }

        if (e.Source is TextBox && e.Key is Key.Left or Key.Right)
        {
            return;
        }

        if (e.Key is Key.Escape)
        {
            Leave();
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down)
        {
            Step(e.Key is Key.Down ? 1 : -1, 0);
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            // Поперёк пульт ходит по кнопкам строки и из карточки не уходит.
            Step(0, e.Key is Key.Right ? 1 : -1);
            e.Handled = true;
        }
    }

    // Короткое нажатие вводит пульт в карточку, долгое уже открыло меню. Отпускание гасится: иначе оно
    // нажимает контрол, на который только что сел фокус.
    private void OnCardKeyUp(object? sender, KeyEventArgs e)
    {
        if (!_holding || e.Key is not (Key.Enter or Key.Space))
        {
            return;
        }

        _holding = false;
        _press.Stop();
        if (!_menued)
        {
            Enter();
        }

        _menued = false;
        e.Handled = true;
    }

    // Удержание центральной кнопки выносит меню карточки.
    private void OnPressHeld(object? sender, EventArgs e)
    {
        _press.Stop();
        if (_holding)
        {
            _menued = _reorder.ShowMenu();
        }
    }

    private void OnActionLostFocus(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsEffectivelyVisible && !ProfileAction.ActionButton.IsEffectivelyVisible
                && TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() is null)
            {
                Leave();
            }
        }, DispatcherPriority.Loaded);
    }

    // Фокус ушёл на сторону: карточка перестаёт держать пульт внутри себя.
    private void OnCardLostFocus(object? sender, RoutedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsKeyboardFocusWithin || !_entered)
            {
                return;
            }

            _entered = false;
            ApplyStopFocus();
        });
    }

    private void Enter()
    {
        _entered = true;
        ApplyStopFocus();
        var rows = Rows();
        if (rows.Count == 0)
        {
            Leave();
            return;
        }

        var first = rows[0].Contains(ConnectPart) ? ConnectPart : rows[0][0];
        if (!first.Focus(NavigationMethod.Directional))
        {
            Leave();
        }
    }

    private void Leave()
    {
        _entered = false;
        ApplyStopFocus();
        FacePart.Focus(NavigationMethod.Directional);
    }

    // Водит по контролам карточки: вниз-вверх между строками, вправо-влево по кнопкам строки, на краях стоит.
    private void Step(int rows, int cols)
    {
        var grid = Rows();
        if (grid.Count == 0)
        {
            Leave();
            return;
        }

        var row = grid.FindIndex(line => line.Exists(stop => stop.IsKeyboardFocusWithin));
        if (row < 0)
        {
            grid[0][0].Focus(NavigationMethod.Directional);
            return;
        }

        var nextRow = row + rows;
        if (nextRow < 0 || nextRow >= grid.Count)
        {
            return;
        }

        var col = grid[row].FindIndex(stop => stop.IsKeyboardFocusWithin);
        var nextCol = Math.Clamp(col + cols, 0, grid[nextRow].Count - 1);
        grid[nextRow][nextCol].Focus(NavigationMethod.Directional);
    }

    // Контролы карточки строками: обновление подписки с подключением сверху, подвал снизу;
    // запертую кнопку туннеля, потухшее и спрятанное обновление пульт пропускает.
    private List<List<Control>> Rows()
    {
        var rows = new List<List<Control>>();
        AddRow([RefreshPart, ConnectPart]);
        AddRow([ProfileAction.ActionButton]);
        var extras = ExtraStops();
        var tags = TagsPart.Presses();
        AddRow([.. extras, .. tags, MovePart, SettingsPart]);
        foreach (var nodes in NodeRows())
        {
            AddRow(nodes);
        }
        return rows;

        void AddRow(List<Control> controls)
        {
            controls.RemoveAll(stop => !stop.IsEffectivelyVisible || !stop.IsEffectivelyEnabled || !stop.Focusable);
            if (controls.Count > 0)
            {
                rows.Add(controls);
            }
        }
    }

    // Пока фокус не вошёл в карточку, её контролы его не берут: шаг ходит по карточкам, а не по кнопкам.
    private void ApplyStopFocus()
    {
        var stop = _entered || !UiPlatform.WalksFocus;
        ConnectPart.Focusable = stop;
        RefreshPart.Focusable = stop;
        ProfileAction.ActionButton.Focusable = stop;
        MovePart.Focusable = stop;
        SettingsPart.Focusable = stop;
        TagsPart.Stops = stop;
        foreach (var row in NodeRows())
        {
            foreach (var control in row)
            {
                control.Focusable = stop;
            }
        }
        foreach (var extra in ExtraStops())
        {
            extra.Focusable = stop;
        }
    }

    private void OnNodeRemoving(VpnPriorityRow row)
    {
        if (!_entered || !NodesPart.IsKeyboardFocusWithin)
        {
            return;
        }

        var cards = NodesPart.GetVisualDescendants().OfType<VpnNodeCard>();
        if (!cards.Any(card => card.DataContext == row && card.IsKeyboardFocusWithin))
        {
            return;
        }

        var next = NodeRows().SelectMany(line => line).FirstOrDefault(stop =>
            stop.DataContext != row && stop.IsEffectivelyVisible && stop.IsEffectivelyEnabled && stop.Focusable);
        if (next?.Focus(NavigationMethod.Directional) != true)
        {
            Leave();
        }
    }

    private void ScheduleNodeFocus()
    {
        if (_focusPending || !UiPlatform.WalksFocus)
        {
            return;
        }

        _focusPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _focusPending = false;
            ApplyStopFocus();
        }, DispatcherPriority.Loaded);
    }

    private IEnumerable<List<Control>> NodeRows()
    {
        for (var index = 0; index < NodesPart.ItemCount; index++)
        {
            var container = NodesPart.ContainerFromIndex(index);
            var card = container?.GetVisualDescendants().OfType<VpnNodeCard>().FirstOrDefault();
            if (card is null)
            {
                continue;
            }

            foreach (var row in card.FocusRows())
            {
                yield return row;
            }
        }
    }

    // Кнопки, добавленные оболочкой в подвал карточки.
    private IEnumerable<Button> ExtraStops() => ExtrasPart.GetVisualDescendants().OfType<Button>();
}
