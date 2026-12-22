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
/// Карточка маршрутизации.
/// </summary>
internal sealed partial class RoutingCard : UserControl
{
    public static readonly StyledProperty<ICommand?> OpenCommandProperty =
        AvaloniaProperty.Register<RoutingCard, ICommand?>(nameof(OpenCommand));

    public static readonly StyledProperty<ICommand?> SelectCommandProperty =
        AvaloniaProperty.Register<RoutingCard, ICommand?>(nameof(SelectCommand));

    public static readonly StyledProperty<ICommand?> PickCommandProperty =
        AvaloniaProperty.Register<RoutingCard, ICommand?>(nameof(PickCommand));

    public static readonly StyledProperty<ActionSheetViewModel?> SheetProperty =
        AvaloniaProperty.Register<RoutingCard, ActionSheetViewModel?>(nameof(Sheet));

    public static readonly StyledProperty<ICommand?> DropCommandProperty =
        AvaloniaProperty.Register<RoutingCard, ICommand?>(nameof(DropCommand));

    // Удержание центральной кнопки, открывающее меню карточки.
    private static readonly TimeSpan MenuHold = TimeSpan.FromMilliseconds(600);

    private readonly ListReorder<RoutingListSummaryViewModel> _reorder;

    private readonly DispatcherTimer _press;

    private bool _entered;

    private bool _holding;

    private bool _menued;

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingCard()
    {
        InitializeComponent();
        _press = new DispatcherTimer { Interval = MenuHold };
        _press.Tick += OnPressHeld;

        // Тело карточки берёт фокус там, где по ней ходят клавишами: оно - вход в её контролы.
        FacePart.Focusable = UiPlatform.WalksFocus;
        _reorder = new ListReorder<RoutingListSummaryViewModel>(this, FacePart, MovePart, ActionsPart, TagsPart, MoveFramePart, ReorderPart,
            () => (DataContext as RoutingListSummaryViewModel)?.Name ?? string.Empty, () => Sheet, ActivePart);
        ApplyStopFocus();

        // Тоннельно: жест читается раньше, чем его возьмут контролы карточки.
        AddHandler(PointerPressedEvent, OnCardPressed, RoutingStrategies.Tunnel);
        GotFocus += OnCardGotFocus;

        AddHandler(KeyDownEvent, OnCardKeyDown, RoutingStrategies.Tunnel);
        if (UiPlatform.WalksFocus)
        {
            AddHandler(KeyUpEvent, OnCardKeyUp, RoutingStrategies.Tunnel);
            LostFocus += OnCardLostFocus;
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
    /// Команда флага применения.
    /// </summary>
    public ICommand? SelectCommand
    {
        get => GetValue(SelectCommandProperty);
        set => SetValue(SelectCommandProperty, value);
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
    public ActionSheetViewModel? Sheet
    {
        get => GetValue(SheetProperty);
        set => SetValue(SheetProperty, value);
    }

    /// <summary>
    /// Команда, принимающая новый порядок карточек.
    /// </summary>
    public ICommand? DropCommand
    {
        get => GetValue(DropCommandProperty);
        set => SetValue(DropCommandProperty, value);
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _reorder.Attach();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _press.Stop();
        _holding = false;
        _reorder.Detach();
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
        }

        if (change.Property == DropCommandProperty)
        {
            _reorder.Dropped = DropCommand;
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

        if (e.Key is Key.Escape)
        {
            Leave();
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down)
        {
            Step(e.Key is Key.Down ? 1 : -1);
            e.Handled = true;
        }
        else if (e.Key is Key.Left or Key.Right)
        {
            // Поперёк контролов пульт из карточки не уходит.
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
        ActivePart.Focus(NavigationMethod.Directional);
    }

    private void Leave()
    {
        _entered = false;
        ApplyStopFocus();
        FacePart.Focus(NavigationMethod.Directional);
    }

    // Водит по контролам карточки, останавливаясь на краях.
    private void Step(int delta)
    {
        Control[] stops = [ActivePart, .. TagsPart.Presses(), MovePart, SettingsPart];
        var at = Array.FindIndex(stops, stop => stop.IsKeyboardFocusWithin);
        var next = at < 0 ? 0 : at + delta;
        if (next >= 0 && next < stops.Length)
        {
            stops[next].Focus(NavigationMethod.Directional);
        }
    }

    // Пока фокус не вошёл в карточку, её контролы его не берут: шаг ходит по карточкам, а не по кнопкам.
    private void ApplyStopFocus()
    {
        var stop = _entered || !UiPlatform.WalksFocus;
        ActivePart.Focusable = stop;
        MovePart.Focusable = stop;
        SettingsPart.Focusable = stop;
        TagsPart.Stops = stop;
    }
}
