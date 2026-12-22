using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Displays the update source warning and its actions.
/// </summary>
internal sealed partial class UpdateFaultHint : UserControl
{
    private readonly PopupFlyoutBase _flyout;

    /// <summary>
    /// ctor
    /// </summary>
    public UpdateFaultHint()
    {
        InitializeComponent();
        _flyout = (PopupFlyoutBase)FlyoutBase.GetAttachedFlyout(MarkPart)!;
        _flyout.OverlayInputPassThroughElement = MarkPart;
    }

    private void OnMarkClick(object? sender, RoutedEventArgs e)
    {
        if (!UiPlatform.UsesActionSheets)
        {
            if (!_flyout.IsOpen)
            {
                _flyout.ShowAt(MarkPart);
            }

            return;
        }

        if (DataContext is not ConnectionViewModel vm)
        {
            return;
        }

        var actions = new List<ActionOption>
        {
            new(Loc.Instance.Get("Main_RecheckUpdatesButton"), Glyphs.Refresh, () => vm.RetryUpdateCommand.Execute(null)),
        };

        if (vm.HasUpdateFaultSources)
        {
            actions.Add(new ActionOption(Loc.Instance.Get("Main_UpdateFaultAll"), Glyphs.Gear,
                () => vm.OpenUpdateSourcesCommand.Execute(null)));
        }

        actions.Add(new ActionOption(Loc.Instance.Get("Main_UpdateFaultMute"), Glyphs.Close,
            () => vm.MuteUpdateFaultCommand.Execute(null)));

        vm.Sheet.Show(vm.UpdateFaultText, string.Empty, actions);
    }

    private void OnRetryClick(object? sender, RoutedEventArgs e)
    {
        _flyout.Hide();
        if (DataContext is ConnectionViewModel vm)
        {
            vm.RetryUpdateCommand.Execute(null);
        }
    }

    private void OnAllClick(object? sender, RoutedEventArgs e)
    {
        _flyout.Hide();
        if (DataContext is ConnectionViewModel vm)
        {
            vm.OpenUpdateSourcesCommand.Execute(null);
        }
    }

    private void OnMuteClick(object? sender, RoutedEventArgs e)
    {
        _flyout.Hide();
        if (DataContext is ConnectionViewModel vm)
        {
            vm.MuteUpdateFaultCommand.Execute(null);
        }
    }
}
