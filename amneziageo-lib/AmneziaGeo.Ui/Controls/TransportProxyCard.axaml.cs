using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.ViewModels;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.Controls;

internal sealed partial class TransportProxyCard : UserControl
{
    public static readonly StyledProperty<TransportProxiesViewModel?> CatalogueProperty =
        AvaloniaProperty.Register<TransportProxyCard, TransportProxiesViewModel?>(nameof(Catalogue));

    private readonly ListReorder<TransportProxyItemViewModel> _reorder;

    /// <summary>
    /// ctor
    /// </summary>
    public TransportProxyCard()
    {
        InitializeComponent();
        _reorder = new ListReorder<TransportProxyItemViewModel>(this, FacePart, MovePart, ActionsPart, DetailsPart, MoveFramePart, ReorderPart,
            () => (DataContext as TransportProxyItemViewModel)?.Address ?? string.Empty, () => Catalogue?.Sheet, SelectedPart);
        AddHandler(KeyDownEvent, OnCardKeyDown, RoutingStrategies.Tunnel);
    }

    public TransportProxiesViewModel? Catalogue
    {
        get => GetValue(CatalogueProperty);
        set => SetValue(CatalogueProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _reorder.Attach();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _reorder.Detach();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (_reorder is null)
        {
            return;
        }

        if (change.Property == CatalogueProperty)
        {
            _reorder.Dropped = Catalogue?.ApplyOrderCommand;
        }
        else if (change.Property == DataContextProperty)
        {
            _reorder.Refresh();
        }
    }

    private void OnPriority(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: TransportProxyItemViewModel item } button && Catalogue is { } catalogue)
        {
            var choices = catalogue.PriorityChoices();
            var command = new AsyncRelayCommand<int>(slot => catalogue.SetPriorityAsync(item, slot));
            TunnelSlotMenu.Present(button, choices, command);
            e.Handled = true;
        }
    }

    private void OnCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (!_reorder.HandleKey(e) && e.Key is Key.Apps)
        {
            e.Handled = _reorder.ShowMenu();
        }
    }
}
