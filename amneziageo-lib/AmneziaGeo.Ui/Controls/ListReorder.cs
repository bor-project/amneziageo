using System.Collections.ObjectModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Controls;

internal sealed class ListReorder<TRow>
    where TRow : class
{
    private static readonly ReorderSession<TRow> Session = new();
    private static readonly HashSet<ListReorder<TRow>> Attached = [];
    private static readonly HashSet<Visual> Watched = [];
    private static ItemsControl? _watched;
    private static bool _checking;
    private readonly Control _item;
    private readonly Button _face;
    private readonly Button _entry;
    private readonly Control _normalActions;
    private readonly Control _footerDetails;
    private readonly Control _frame;
    private readonly ReorderBar _bar;
    private readonly Func<string> _title;
    private readonly Func<ActionSheetViewModel?> _sheet;
    private readonly Control[] _actions;
    private readonly bool _faceFocusable;
    private readonly DispatcherTimer _hold = new() { Interval = TimeSpan.FromMilliseconds(550) };
    private ItemsControl? _entryList;
    private TopLevel? _pressRoot;
    private IPointer? _pointer;
    private Point _origin;
    private bool _consumed;

    static ListReorder()
    {
        Session.Changed += UpdateSession;
    }

    /// <summary>
    /// ctor
    /// </summary>
    public ListReorder(Control item, Button face, Button entry, Control normalActions, Control footerDetails,
        Control frame, ReorderBar bar,
        Func<string> title, Func<ActionSheetViewModel?> sheet, params Control[] actions)
    {
        _item = item;
        _face = face;
        _entry = entry;
        _normalActions = normalActions;
        _footerDetails = footerDetails;
        _frame = frame;
        _bar = bar;
        _title = title;
        _sheet = sheet;
        _actions = actions;
        _faceFocusable = face.Focusable;
        _hold.Tick += OnHeld;
        entry.Click += (_, _) => Start();
        bar.MoveRequested += Move;
        bar.Completed += () => Finish(cancel: false);
        bar.Canceled += () => Finish(cancel: true);
        item.AddHandler(InputElement.PointerPressedEvent, OnPressed, RoutingStrategies.Tunnel);
        item.AddHandler(InputElement.PointerCaptureLostEvent, OnCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    public ICommand? Dropped { get; set; }

    private ItemsControl? List => _item.FindAncestorOfType<ItemsControl>();

    private bool Ordering => Session.Row is not null && ReferenceEquals(Session.Row, _item.DataContext)
        && ReferenceEquals(Session.Rows, List?.ItemsSource);

    private int Columns => List?.ItemsPanelRoot is UniformGrid { Columns: > 0 } grid ? grid.Columns : 1;

    private bool CanStart => List is { ItemsSource: ObservableCollection<TRow> { Count: > 1 } }
        && _item.DataContext is TRow && Dropped?.CanExecute(null) == true;

    public static bool IsPreviewing(ObservableCollection<TRow> rows) => ReferenceEquals(Session.Rows, rows);

    public static bool CancelPreview(Visual scope)
    {
        var active = Attached.FirstOrDefault(item => item.Ordering && item._item.IsEffectivelyVisible
            && item._item.GetSelfAndVisualAncestors().Contains(scope));
        if (active is null)
        {
            return false;
        }

        active.Finish(cancel: true);
        return true;
    }

    public void Attach()
    {
        Attached.Add(this);
        _entryList = List;
        if (_entryList is { } list)
        {
            list.PropertyChanged += OnListPropertyChanged;
        }

        UpdateEntryVisibility();
        Refresh();
    }

    public void Detach()
    {
        ClearPress();
        if (_entryList is { } list)
        {
            list.PropertyChanged -= OnListPropertyChanged;
            _entryList = null;
        }

        Attached.Remove(this);
        CheckVisibility();
    }

    private void OnListPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ItemsControl.ItemCountProperty)
        {
            UpdateEntryVisibility();
        }
    }

    private void UpdateEntryVisibility() => _entry.IsVisible = _entryList is { ItemCount: > 1 };

    public void Refresh()
    {
        var ordering = Ordering;
        _normalActions.IsVisible = !ordering;
        _footerDetails.Opacity = ordering ? 0 : 1;
        _footerDetails.IsEnabled = !ordering;
        _footerDetails.IsHitTestVisible = !ordering;
        _frame.IsVisible = ordering;
        _face.Focusable = ordering || _faceFocusable;
        foreach (var action in _actions)
        {
            action.IsHitTestVisible = !ordering;
        }

        var columns = Columns;
        if (_bar.GetVisualParent() is Panel actionArea)
        {
            actionArea.MinWidth = ReorderBar.WidthFor(columns);
        }

        _bar.Update(ordering, columns, delta => ordering && Session.CanMove(delta, columns));
    }

    public bool ShowMenu()
    {
        if (!CanStart || _sheet() is not { } sheet)
        {
            return false;
        }

        var row = _item.DataContext;
        CardMenu.Present(sheet, _title(), () =>
        {
            if (ReferenceEquals(row, _item.DataContext))
            {
                Start();
            }
        });
        return true;
    }

    public bool HandleKey(KeyEventArgs e)
    {
        if (!Ordering)
        {
            return false;
        }

        if (e.Key is Key.Left or Key.Right or Key.Up or Key.Down)
        {
            var step = CardGesture.Step(e.Key, Columns);
            if (step != 0)
            {
                Move(step);
            }

            e.Handled = true;
        }
        else if (e.Key is Key.Enter or Key.Space && !_bar.IsKeyboardFocusWithin)
        {
            Finish(cancel: false);
            e.Handled = true;
        }
        else if (e.Key is Key.Escape or Key.BrowserBack)
        {
            Finish(cancel: true);
            e.Handled = true;
        }

        return true;
    }

    private void Start()
    {
        if (!_item.IsEffectivelyVisible || !CanStart || List is not { } list || list.ItemsSource is not ObservableCollection<TRow> rows
            || _item.DataContext is not TRow row || Dropped is not { } drop)
        {
            return;
        }

        Session.Begin(rows, row, () => drop.Execute(null));
        Land(list, row, focusEntry: false);
    }

    private void Move(int delta)
    {
        var columns = Columns;
        if (!Ordering || List is not { } list || Session.Row is not { } row || !Session.CanMove(delta, columns))
        {
            return;
        }

        var scroll = list.FindAncestorOfType<ScrollViewer>();
        var anchorY = scroll is { ScrollBarMaximum.Y: > 0 } ? _bar.TranslatePoint(default, scroll)?.Y : null;
        if (anchorY.HasValue)
        {
            ListMotion.SkipNextAnimation(list);
        }

        var index = Session.Move(delta, columns);
        Land(list, row, focusEntry: false, anchorY, index);
    }

    private void Finish(bool cancel)
    {
        if (!Ordering)
        {
            return;
        }

        var list = List;
        var row = Session.Row;
        if (cancel)
        {
            Session.Cancel();
        }
        else
        {
            Session.Commit();
        }

        Land(list, row, focusEntry: true);
    }

    private static void Land(ItemsControl? list, TRow? row, bool focusEntry, double? anchorY = null, int index = -1)
    {
        if (list is null || row is null)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!focusEntry && !ReferenceEquals(Session.Row, row))
            {
                return;
            }

            if (index >= 0 && list.IsEffectivelyVisible && list.ContainerFromItem(row) is null)
            {
                list.ScrollIntoView(index);
            }

            var card = Attached.FirstOrDefault(item => ReferenceEquals(item.List, list)
                && ReferenceEquals(item._item.DataContext, row) && item._item.IsEffectivelyVisible)
                ?? Attached.FirstOrDefault(item => ReferenceEquals(item._item.DataContext, row) && item._item.IsEffectivelyVisible);
            if (card is null)
            {
                return;
            }

            if (UiPlatform.WalksFocus)
            {
                var target = focusEntry && card._entry.Focusable ? card._entry : card._face;
                target.Focus(NavigationMethod.Directional);
            }

            if (anchorY is { } y && ReferenceEquals(card.List, list)
                && list.FindAncestorOfType<ScrollViewer>() is { } scroll
                && card._bar.TranslatePoint(default, scroll) is { } anchor)
            {
                var offset = scroll.Offset;
                scroll.Offset = new Vector(offset.X, Math.Clamp(offset.Y + anchor.Y - y, 0, scroll.ScrollBarMaximum.Y));
                return;
            }

            if (card.List?.ContainerFromItem(row) is Control container
                && container.GetVisualParent() is Control panel)
            {
                panel.BringIntoView(container.Bounds);
            }
        }, DispatcherPriority.Loaded);
    }

    private void OnPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || UiPlatform.IsTelevision || Session.Row is not null
            || !CanStart || TopLevel.GetTopLevel(_item) is not { } root || e.Source is not Visual source
            || source.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault() != _face)
        {
            return;
        }

        ClearPress();
        _pressRoot = root;
        _pointer = e.Pointer;
        _origin = e.GetPosition(root);
        root.AddHandler(InputElement.PointerMovedEvent, OnMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        root.AddHandler(InputElement.PointerReleasedEvent, OnReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        _hold.Start();
    }

    private void OnMoved(object? sender, PointerEventArgs e)
    {
        if (_hold.IsEnabled && e.Pointer == _pointer && _pressRoot is { } root)
        {
            var delta = e.GetPosition(root) - _origin;
            if (Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) >= 5)
            {
                ClearPress();
            }
        }
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer == _pointer)
        {
            e.Handled |= _consumed;
            ClearPress();
        }
    }

    private void OnCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _pointer && _hold.IsEnabled)
        {
            ClearPress();
        }
    }

    private void ClearPress()
    {
        _hold.Stop();
        _pressRoot?.RemoveHandler(InputElement.PointerMovedEvent, OnMoved);
        _pressRoot?.RemoveHandler(InputElement.PointerReleasedEvent, OnReleased);
        _pressRoot = null;
        _pointer = null;
        _consumed = false;
    }

    private void OnHeld(object? sender, EventArgs e)
    {
        _hold.Stop();
        if (_item.IsEffectivelyVisible && _pointer is not null)
        {
            _consumed = ShowMenu();
        }
    }

    private static void UpdateSession()
    {
        foreach (var item in Attached.ToArray())
        {
            item.Refresh();
        }

        Watch(VisibleItem()?.List);
        CheckVisibility();
    }

    private static ListReorder<TRow>? VisibleItem() =>
        Attached.FirstOrDefault(item => item.Ordering && item._item.IsEffectivelyVisible);

    private static void Watch(ItemsControl? list)
    {
        if (ReferenceEquals(_watched, list))
        {
            return;
        }

        foreach (var visual in Watched)
        {
            visual.PropertyChanged -= OnVisibilityChanged;
        }

        Watched.Clear();
        if (_watched is not null)
        {
            _watched.LayoutUpdated -= OnLayout;
        }

        _watched = list;
        if (list is not null)
        {
            list.LayoutUpdated += OnLayout;
            foreach (var visual in list.GetSelfAndVisualAncestors())
            {
                Watched.Add(visual);
                visual.PropertyChanged += OnVisibilityChanged;
            }
        }
    }

    private static void OnVisibilityChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty || e.Property == ItemsControl.ItemsSourceProperty)
        {
            CheckVisibility();
        }
    }

    private static void OnLayout(object? sender, EventArgs e)
    {
        foreach (var item in Attached.Where(item => item.Ordering))
        {
            item.Refresh();
        }

        CheckVisibility();
    }

    private static void CheckVisibility()
    {
        if (_checking || Session.Row is null)
        {
            return;
        }

        _checking = true;
        Dispatcher.UIThread.Post(() =>
        {
            _checking = false;
            var item = VisibleItem();
            if (Session.Row is not null && item is null)
            {
                Session.Cancel();
            }
            else
            {
                Watch(item?.List);
            }
        }, DispatcherPriority.Background);
    }
}
