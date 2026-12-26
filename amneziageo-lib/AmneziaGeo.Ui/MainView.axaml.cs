using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Templates;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui;

/// <summary>
/// Shared home and settings surface hosted by both desktop and mobile applications.
/// Feeds its width to the view-model and lays out the settings columns for the compact / wide split.
/// </summary>
public sealed partial class MainView : UserControl
{
    private MainWindowViewModel? _vm;
    private TopLevel? _topLevel;
    private Grid? _settingsBody;
    private ScrollViewer? _contentScroll;
    private Border? _contentPane;
    private Border? _railPane;
    private StackPanel? _railMenu;

    // Кто открыл шторку: ему возвращается фокус, когда она уходит.
    private Control? _sheetOrigin;

    // Замер пауз окна после ввода.
    private readonly StallWatch _stalls;

    /// <summary>
    /// ctor
    /// </summary>
    public MainView() : this(null)
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal MainView(string? installedVersion)
    {
        _stalls = new StallWatch(() => Environment.TickCount64, Later, () => _vm?.CurrentView ?? string.Empty, message => _ = _vm?.LogUiStallAsync(message));
        InitializeComponent();
        HomeVersion.Text = string.IsNullOrEmpty(installedVersion)
            ? typeof(MainView).Assembly.GetName().Version?.ToString()
            : installedVersion;
        HomeRestartHint.FocusFallback = HomePowerButton;
        DataContextChanged += OnDataContextChanged;
        SizeChanged += OnViewSizeChanged;
    }

    private async void OnCopyInitialStatusDetails(object? sender, RoutedEventArgs e)
    {
        if (_vm is not { InitialStatusTimedOut: true } vm)
        {
            return;
        }

        var version = Assembly.GetEntryAssembly()?.GetName().Version;
        var pipe = vm.Home.IsConnected ? "connected" : "disconnected";
        var details = $"AmneziaGeo {version}; Windows {Environment.OSVersion.Version}" + Environment.NewLine
            + $"No initial agent status in {MainWindowViewModel.InitialStatusTimeoutSeconds} s. Agent pipe: {pipe}.";
        await ExportActions.CopyToClipboardAsync(this, details).ConfigureAwait(false);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.Home.PropertyChanged -= OnHomePropertyChanged;
            _vm.Sheet.PropertyChanged -= OnSheetPropertyChanged;
        }

        _vm = DataContext as MainWindowViewModel;
        if (_vm is not null)
        {
            _vm.WindowWidth = Bounds.Width > 0 ? Bounds.Width : 987;
            _vm.Diagnostics.Logs.ViewportHeight = _contentScroll?.Bounds.Height ?? 0;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.Home.PropertyChanged += OnHomePropertyChanged;
            _vm.Sheet.PropertyChanged += OnSheetPropertyChanged;
            ApplySettingsLayout();
            if (_vm.ShowTermsGate)
            {
                FocusCurrentScreen();
            }
        }
    }

    // Пульту и клавиатуре нужна точка входа в шторку: иначе стрелки ходят по экрану за ней. Закрываясь, шторка
    // уносит с собой строку, на которой стоял фокус, - вернуть его тому, кто её открыл.
    private void OnSheetPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not nameof(ActionSheetViewModel.IsOpen))
        {
            return;
        }

        if (_vm?.Sheet.IsOpen == true)
        {
            _sheetOrigin = _topLevel?.FocusManager?.GetFocusedElement() as Control;
            Dispatcher.UIThread.Post(
                () => Controls.PaneFocus.FocusFirst(SheetOptions),
                DispatcherPriority.Loaded);
            return;
        }

        var origin = _sheetOrigin;
        _sheetOrigin = null;
        Dispatcher.UIThread.Post(
            () =>
            {
                // Способ мог увести на другой экран - там свой фокус.
                if (origin is null || !origin.IsEffectivelyVisible)
                {
                    return;
                }

                if (_topLevel?.FocusManager?.GetFocusedElement() is Visual live && TopLevel.GetTopLevel(live) is not null)
                {
                    return;
                }

                origin.Focus(NavigationMethod.Directional);
            },
            DispatcherPriority.Loaded);
    }

    // Нажатие мимо карточки убирает шторку.
    private void OnSheetScrimPressed(object? sender, PointerPressedEventArgs e)
    {
        if (ReferenceEquals(e.Source, sender))
        {
            _vm?.Sheet.CloseCommand.Execute(null);
        }
    }

    // A loader stands in for the home content until the first agent snapshot, so the connect control cannot take
    // focus at open; seat it once it appears.
    private void OnHomePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionViewModel.IsReady) && _vm?.IsHome == true)
        {
            FocusCurrentScreen();
        }
    }

    private void OnViewSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.WindowWidth = e.NewSize.Width;
        }
    }

    // Height of the pane the sections stand in. The diagnostics viewer lays its head and body out against it,
    // and it is read here because the pane does not depend on what any section puts in it.
    private void OnContentSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_vm is not null)
        {
            _vm.Diagnostics.Logs.ViewportHeight = e.NewSize.Height;
        }
    }

    /// <inheritdoc/>
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _topLevel = TopLevel.GetTopLevel(this);
        SitePages.Host = _topLevel;
        if (_topLevel is not null)
        {
            _topLevel.BackRequested += OnBackRequested;
            _topLevel.AddHandler(KeyDownEvent, OnTopLevelKeyDown, RoutingStrategies.Bubble);
            _topLevel.AddHandler(KeyDownEvent, OnSeatKeyDown, RoutingStrategies.Tunnel);
            _topLevel.AddHandler(KeyDownEvent, OnWatchedKey, RoutingStrategies.Tunnel, handledEventsToo: true);
            _topLevel.AddHandler(PointerPressedEvent, OnWatchedPress, RoutingStrategies.Tunnel, handledEventsToo: true);
            _topLevel.PropertyChanged += OnWindowChanged;
        }

        if (_topLevel is Window window)
        {
            _vm?.WindowShown(window.WindowState != WindowState.Minimized);
        }

        FocusCurrentScreen();
    }

    /// <inheritdoc/>
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            _topLevel.RemoveHandler(KeyDownEvent, OnTopLevelKeyDown);
            _topLevel.RemoveHandler(KeyDownEvent, OnSeatKeyDown);
            _topLevel.RemoveHandler(KeyDownEvent, OnWatchedKey);
            _topLevel.RemoveHandler(PointerPressedEvent, OnWatchedPress);
            _topLevel.PropertyChanged -= OnWindowChanged;
            if (ReferenceEquals(SitePages.Host, _topLevel))
            {
                SitePages.Host = null;
            }

            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void OnWindowChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.WindowStateProperty && sender is Window window)
        {
            var minimized = window.WindowState == WindowState.Minimized;
            var wasMinimized = e.GetOldValue<WindowState>() == WindowState.Minimized;
            if (minimized != wasMinimized)
            {
                _vm?.WindowShown(!minimized);
            }
        }
    }

    // Нажатие клавиши начинает замер пауз окна.
    private void OnWatchedKey(object? sender, KeyEventArgs e)
    {
        _stalls.Input("a key press");
    }

    // Касание и щелчок начинают замер пауз окна.
    private void OnWatchedPress(object? sender, PointerPressedEventArgs e)
    {
        _stalls.Input("a tap");
    }

    // Ставит шаг замера в очередь окна ниже ввода и отрисовки.
    private static void Later(Action step, int delayMs)
    {
        if (delayMs <= 0)
        {
            Dispatcher.UIThread.Post(step, DispatcherPriority.Background);
            return;
        }

        DispatcherTimer.RunOnce(step, TimeSpan.FromMilliseconds(delayMs), DispatcherPriority.Background);
    }

    // Escape is taken at the top level: with nothing focused the key event never routes through this view.
    private void OnTopLevelKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key is Key.Escape && NavigateBack())
        {
            e.Handled = true;
        }
    }

    // Навигационная клавиша сажает потерянный фокус.
    private void OnSeatKeyDown(object? sender, KeyEventArgs e)
    {
        if (!e.Handled && e.Key is Key.Tab or Key.Down or Key.Up or Key.Left or Key.Right)
        {
            e.Handled = SeatFocus();
        }
    }

    // Ставит фокус на начало показанного экрана.
    private bool SeatFocus()
    {
        if (!UiPlatform.WalksFocus || _vm is null || _vm.Sheet.IsOpen || Focused())
        {
            return false;
        }

        if (!_vm.IsSettings)
        {
            return HomePowerButton.IsEffectivelyVisible && HomePowerButton.Focus(NavigationMethod.Directional);
        }

        return (_contentPane?.IsEffectivelyVisible == true && Controls.PaneFocus.FocusFirst(_contentPane))
            || FocusRail(NavigationMethod.Directional);
    }

    // Фокус стоит на контроле, который ещё на экране.
    private bool Focused() =>
        _topLevel?.FocusManager?.GetFocusedElement() is Control control
        && !ReferenceEquals(control, _topLevel)
        && control.IsEffectivelyVisible
        && TopLevel.GetTopLevel(control) is not null;

    // Android back button. Unhandled it finishes the activity, so settings would quit the app instead of
    // stepping back; the system still gets it from home.
    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (!e.Handled && NavigateBack())
        {
            e.Handled = true;
        }
    }

    // The back arrow. With the on-screen keyboard up the press only drops it and the screen stays: a
    // multiline field spends Enter on a line break, leaving no other way to put the keyboard away.
    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        if (SoftInputBridge.Dismiss())
        {
            return;
        }

        if (!CancelCardReorder())
        {
            _vm?.NavBackCommand.Execute(null);
        }
    }

    // Escape and the back button take the back arrow's route: out of a card the remote stepped into, then
    // the section detail, then home.
    private bool NavigateBack()
    {
        if (_vm?.Sheet.IsOpen == true)
        {
            _vm.Sheet.CloseCommand.Execute(null);
            return true;
        }

        if (CancelCardReorder())
        {
            return true;
        }

        if (_vm is null)
        {
            return false;
        }

        // Home itself hands the key to the system.
        if (!_vm.IsSettings)
        {
            return false;
        }

        // Out of the content pane the step back lands in the section menu, not on home; a sub-view of the
        // section closes first, as it always did.
        if (!_vm.SettingsStepsBack
            && _railPane?.IsEffectivelyVisible == true
            && _topLevel?.FocusManager?.GetFocusedElement() is Visual inPane
            && _contentPane?.IsVisualAncestorOf(inPane) == true
            && FocusRail(NavigationMethod.Directional))
        {
            return true;
        }

        _vm.NavBackCommand.Execute(null);
        return true;
    }

    private bool CancelCardReorder() =>
        Controls.ListReorder<ConfigItemViewModel>.CancelPreview(this)
        || Controls.ListReorder<RoutingListSummaryViewModel>.CancelPreview(this)
        || Controls.ListReorder<TransportProxyItemViewModel>.CancelPreview(this);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainWindowViewModel.IsCompact)
            or nameof(MainWindowViewModel.SettingsDetailOpen)
            or nameof(MainWindowViewModel.IsSettings))
        {
            ApplySettingsLayout();
        }

        // The detail pane takes the focus off the section rail: with the rail hidden, a remote press
        // would land on its row and close the pane the user just opened.
        if (e.PropertyName is nameof(MainWindowViewModel.SettingsDetailOpen) && _vm?.SettingsDetailOpen == true
            && UiPlatform.WalksFocus)
        {
            Dispatcher.UIThread.Post(() => Controls.PaneFocus.FocusFirst(_contentPane), DispatcherPriority.Loaded);
        }

        if (e.PropertyName is nameof(MainWindowViewModel.IsHome)
            or nameof(MainWindowViewModel.IsSettings)
            or nameof(MainWindowViewModel.ShowTermsGate))
        {
            FocusCurrentScreen();
        }

        // Текст из «О приложении» открывается с начала, а не с прокрутки раздела, откуда пришли.
        if (e.PropertyName is nameof(MainWindowViewModel.IsSettingsLegal) && _vm?.IsSettingsLegal == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_contentScroll is { } scroll)
                {
                    scroll.Offset = default;
                }
            }, DispatcherPriority.Loaded);
        }
    }

    // Seats initial D-pad focus on each screen so an Android TV remote always has a starting point:
    // the connect control on home, the active section row in settings. On a television both take
    // NavigationMethod.Directional, so the ring marks the entry point as soon as the screen appears.
    private void FocusCurrentScreen()
    {
        var vm = _vm;
        if (vm is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (_vm != vm)
            {
                return;
            }

            // Пульт и клавиатура начинают с текста условий: стрелки его листают.
            if (vm.ShowTermsGate)
            {
                TermsScroll.Focus(UiPlatform.IsTelevision ? NavigationMethod.Directional : NavigationMethod.Unspecified);
                return;
            }

            if (vm.IsHome)
            {
                HomePowerButton.Focus(UiPlatform.IsTelevision ? NavigationMethod.Directional : NavigationMethod.Unspecified);
            }
            else if (vm.IsSettings)
            {
                FocusRail(UiPlatform.IsTelevision ? NavigationMethod.Directional : NavigationMethod.Unspecified);
            }
        }, DispatcherPriority.Loaded);
    }

    // Puts the focus on the open section row.
    private bool FocusRail(NavigationMethod method)
    {
        if (_railMenu is null)
        {
            return false;
        }

        var rows = _railMenu.Children.OfType<Button>();
        var target = rows.FirstOrDefault(b => b.Classes.Contains("active")) ?? rows.FirstOrDefault();
        return target?.Focus(method) == true;
    }

    // Rail -> content. Directional focus picks its target by geometry, so a rail row that lines up with
    // nothing in the pane leaves the remote in the menu (#201).
    private void OnRailKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not Key.Right || _contentPane?.IsEffectivelyVisible != true)
        {
            return;
        }

        e.Handled = Controls.PaneFocus.FocusFirst(_contentPane);
    }

    // A footer action takes its own bar off the screen; without this the focus falls out of the pane onto the
    // header's back arrow instead of the section the edit belonged to.
    private void OnFooterAction(object? sender, RoutedEventArgs e)
    {
        if (!UiPlatform.WalksFocus)
        {
            return;
        }

        Dispatcher.UIThread.Post(
            () =>
            {
                if (_topLevel?.FocusManager?.GetFocusedElement() is Visual focused
                    && _contentPane?.IsVisualAncestorOf(focused) == true)
                {
                    return;
                }

                Controls.PaneFocus.FocusFirst(_contentPane);
            },
            DispatcherPriority.Loaded);
    }

    private void OnNetworkRepairLink(object? sender, RoutedEventArgs e)
    {
        _vm?.ShowNetworkRepair();
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is { ShowContent: true, IsSettingsGeneral: true } && _contentScroll is { } scroll)
            {
                var general = scroll.GetVisualDescendants().OfType<Views.GeneralView>().FirstOrDefault();
                general?.RevealNetworkRepair();
            }
        }, DispatcherPriority.Background);
    }

    // The update row on home opens the sheet that carries the step itself: download, install or cancel the
    // download, next to dropping the offer and to leaving it as it stands.
    private void OnHomeUpdate(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        var general = _vm.General;
        var options = new List<ActionOption>();
        if (general.DownloadActive)
        {
            options.Add(new ActionOption(
                Loc.Instance.Get("Main_CancelDownloadButton"),
                Glyphs.Close,
                () => general.CancelDownloadCommand.Execute(null)));
        }
        else if (general.UpdateDownloaded && !general.UpdateInstalling)
        {
            options.Add(new ActionOption(
                Loc.Instance.Get("Main_InstallButton"),
                Glyphs.Install,
                () => general.ApplyUpdateCommand.Execute(null)));
        }
        else if (!general.UpdateDownloaded)
        {
            options.Add(new ActionOption(
                Loc.Instance.Get("Main_DownloadButton"),
                Glyphs.Download,
                () => general.DownloadUpdateCommand.Execute(null)));
        }

        if (!general.DownloadActive)
        {
            options.Add(new ActionOption(
                Loc.Instance.Get("Main_HideButton"),
                Glyphs.Close,
                () => general.DismissUpdateBannerCommand.Execute(null)));
        }

        options.Add(new ActionOption(Loc.Instance.Get("Main_CancelButton"), Glyphs.Close, () => { }));

        Controls.ActionOptions.Present(
            sender as Control,
            _vm.Sheet,
            Loc.Instance.Get("Main_UpdateSection"),
            general.UpdateBannerText,
            options);
    }

    // Место сервера на строке главного экрана: тот же список, что падает из бейджа карточки.
    private void OnPickHomeSlot(object? sender, RoutedEventArgs e)
    {
        if (sender is Control anchor && anchor.DataContext is FleetConfigItemViewModel card)
        {
            TunnelSlotMenu.Present(anchor, card);
        }
    }

    // «Показать все серверы» на главном ведёт в каталог.
    private void OnShowAllServers(object? sender, RoutedEventArgs e)
    {
        (DataContext as MainWindowViewModel)?.ShowConfigs();
    }

    // «Добавить конфигурацию» на главном: способ выбирается здесь же, настройки открываются уже под него.
    private void OnAddConfigOptions(object? sender, RoutedEventArgs e)
    {
        if (_vm is null)
        {
            return;
        }

        Controls.ConfigAddOptions.Present(sender as Control, this, _vm.Config, _ => _vm.OpenConfigImport());
    }

    // Up / down inside a pane walk the tab order instead of the geometry: a narrow control standing beside a
    // wide one (a link over a field, a button in a row) never lies under the moving edge, so directional focus
    // steps over it and the remote can never reach it.
    private void OnPaneKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Down or Key.Up) || sender is not Visual pane)
        {
            return;
        }

        e.Handled = MoveInTabOrder(pane, e.Key is Key.Down);
    }

    // The sheet stands over a screen whose own controls lie right behind its rows, so its keys wrap inside the
    // card instead of handing the focus to what the sheet covers.
    private void OnSheetKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key is not (Key.Down or Key.Up) || sender is not Visual card)
        {
            return;
        }

        e.Handled = MoveInTabOrder(card, e.Key is Key.Down, wrap: true);
    }

    private bool MoveInTabOrder(Visual pane, bool forward, bool wrap = false)
    {
        // A multiline box spends the key on its own caret.
        if (_topLevel?.FocusManager?.GetFocusedElement() is not Visual focused
            || focused is TextBox { AcceptsReturn: true }
            || !pane.IsVisualAncestorOf(focused))
        {
            return false;
        }

        var stops = TabStops(pane);
        var at = stops.IndexOf((Control)focused);
        if (at < 0)
        {
            return false;
        }

        for (var i = 1; i < stops.Count; i++)
        {
            var index = at + (forward ? i : -i);
            if (index < 0 || index >= stops.Count)
            {
                // Off the pane: a trapped pane goes round to its own first stop.
                if (!wrap)
                {
                    return false;
                }

                index = (index + stops.Count) % stops.Count;
            }

            // A row is crossed by up and down and walked by left and right: a neighbour beside the control the key
            // was pressed on is not a stop on the way out of the row.
            var next = stops[index];
            if (Controls.PaneFocus.SharesRow(pane, focused, next))
            {
                continue;
            }

            next.BringIntoView();
            return next.Focus(NavigationMethod.Directional);
        }

        return false;
    }

    // Стопы табуляции пана по порядку дерева.
    private static List<Control> TabStops(Visual pane) =>
        [.. pane.GetVisualDescendants().OfType<Control>().Where(control => control.Focusable
            && KeyboardNavigation.GetIsTabStop(control) && control.IsEffectivelyVisible && control.IsEffectivelyEnabled)];

    // Content -> rail. A control on the pane's left edge hands the focus back to the section menu.
    private void OnContentKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is not Visual pane)
        {
            return;
        }

        if (!e.Handled && e.Key is Key.Down or Key.Up)
        {
            e.Handled = MoveInTabOrder(pane, e.Key is Key.Down);
            return;
        }

        if (e.Handled || e.Key is not Key.Left || _railPane?.IsEffectivelyVisible != true)
        {
            return;
        }

        if (_topLevel?.FocusManager?.GetFocusedElement() is not Visual focused
            || Controls.PaneFocus.HasNeighbour(pane, focused, NavigationDirection.Left))
        {
            return;
        }

        e.Handled = FocusRail(NavigationMethod.Directional);
    }

    // Sizes the rail / splitter / content columns for the current mode: side by side when wide, a single
    // full-width column (rail or content) when compact. Star columns do not collapse when hidden, so the widths
    // are set here rather than by visibility alone.
    private void ApplySettingsLayout()
    {
        if (_vm?.IsSettings != true)
        {
            return;
        }

        if (_settingsBody is null)
        {
            var shell = BuildSettingsTemplate(SettingsHost, "SettingsShell");
            _settingsBody = shell.FindControl<Grid>("SettingsBody")!;
            _railPane = shell.FindControl<Border>("RailPane")!;
            _railMenu = shell.FindControl<StackPanel>("RailMenu")!;
            _contentPane = shell.FindControl<Border>("ContentPane")!;
            SettingsHost.Content = shell;
        }

        if (_vm.ShowContent && _contentScroll is null && _contentPane is { } pane)
        {
            var detail = BuildSettingsTemplate(pane, "SettingsDetail");
            _contentScroll = detail.FindControl<ScrollViewer>("ContentScroll")!;
            _contentScroll.SizeChanged += OnContentSizeChanged;
            pane.Child = detail;
        }

        var cols = _settingsBody.ColumnDefinitions;
        if (!_vm.IsCompact)
        {
            cols[0].MinWidth = 210;
            cols[0].MaxWidth = 320;
            cols[0].Width = new GridLength(260);
            cols[1].Width = GridLength.Auto;
            cols[2].MinWidth = 440;
            cols[2].Width = new GridLength(1, GridUnitType.Star);
        }
        else if (_vm.SettingsDetailOpen)
        {
            cols[0].MinWidth = 0;
            cols[0].MaxWidth = double.PositiveInfinity;
            cols[0].Width = new GridLength(0);
            cols[1].Width = new GridLength(0);
            cols[2].MinWidth = 0;
            cols[2].Width = new GridLength(1, GridUnitType.Star);
        }
        else
        {
            cols[0].MinWidth = 0;
            cols[0].MaxWidth = double.PositiveInfinity;
            cols[0].Width = new GridLength(1, GridUnitType.Star);
            cols[1].Width = new GridLength(0);
            cols[2].MinWidth = 0;
            cols[2].Width = new GridLength(0);
        }
    }

    private static Control BuildSettingsTemplate(Control host, string key)
    {
        var template = (DataTemplate)host.Resources[key]!;
        var content = TemplateContent.Load(template.Content)!;
        NameScope.SetNameScope(content.Result, content.NameScope);
        return content.Result;
    }
}
