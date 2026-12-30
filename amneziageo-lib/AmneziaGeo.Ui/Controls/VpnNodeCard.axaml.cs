using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Controls;

internal sealed partial class VpnNodeCard : UserControl
{
    /// <summary>
    /// ctor
    /// </summary>
    public VpnNodeCard()
    {
        InitializeComponent();
        SizeChanged += OnCardResized;
        SwitchPart.LostFocus += OnSwitchLostFocus;
    }

    private bool _wide;

    private void OnSwitchLostFocus(object? sender, RoutedEventArgs e)
    {
        if (SwitchPart.IsEffectivelyEnabled)
        {
            return;
        }

        var row = DataContext;
        Dispatcher.UIThread.Post(() =>
        {
            var focus = TopLevel.GetTopLevel(this)?.FocusManager;
            if (focus is not null && focus.GetFocusedElement() is null
                && DataContext == row && PriorityPart.IsEffectivelyVisible && PriorityPart.IsEffectivelyEnabled)
            {
                PriorityPart.Focus(NavigationMethod.Directional);
            }
        }, DispatcherPriority.Send);
    }

    private void OnCardResized(object? sender, SizeChangedEventArgs e)
    {
        var wide = e.NewSize.Width >= 495;
        if (_wide == wide)
        {
            return;
        }

        _wide = wide;
        var row = wide ? 0 : 1;
        var column = wide ? 1 : 0;
        var titleSpan = wide ? 1 : 3;
        var actionSpan = wide ? 1 : 2;
        var gap = wide ? default : new Thickness(0, 6, 0, 0);
        Grid.SetColumnSpan(TitlePart, titleSpan);
        Grid.SetRow(PriorityPart, row);
        Grid.SetColumn(PriorityPart, column);
        Grid.SetColumnSpan(PriorityPart, actionSpan);
        Grid.SetRow(ToolsPart, row);
        Grid.SetColumnSpan(ToolsPart, actionSpan);
        PriorityPart.Margin = gap;
        ToolsPart.Margin = gap;
    }

    internal IEnumerable<List<Control>> FocusRows()
    {
        if (_wide)
        {
            yield return [PriorityPart, MovePart, EditPart, SwitchPart];
        }
        else
        {
            yield return [SwitchPart];
            yield return [PriorityPart, MovePart, EditPart];
        }
        yield return [UpPart, DownPart];
        yield return [AliasPart];
        yield return [CancelPart, SavePart];
    }

    private void OnVpnPriority(object? sender, RoutedEventArgs e)
    {
        if (DataContext is VpnPriorityRow row)
        {
            TunnelSlotMenu.Present(PriorityPart, row.Choices, row.SetSlotCommand);
            e.Handled = true;
        }
    }
}
