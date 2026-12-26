using Avalonia;
using Avalonia.Controls;
using AmneziaGeo.Ui.ViewModels;

namespace AmneziaGeo.Linux.Ui;

/// <summary>
/// Desktop window hosting the shared application surface.
/// </summary>
public sealed partial class MainWindow : Window
{
    /// <summary>
    /// ctor
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if ((change.Property == IsVisibleProperty || change.Property == WindowStateProperty)
            && DataContext is MainWindowViewModel model)
        {
            var shown = IsVisible && WindowState != WindowState.Minimized;
            model.Diagnostics.Logs.SetWindowShown(shown);
        }
    }
}
