using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;

namespace AmneziaGeo.Ui.Controls;

internal sealed partial class SettingsLinkRow : UserControl
{
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SettingsLinkRow, string?>(nameof(Label));
    public static readonly StyledProperty<string?> LinkTextProperty =
        AvaloniaProperty.Register<SettingsLinkRow, string?>(nameof(LinkText));
    public static readonly StyledProperty<ICommand?> CommandProperty =
        AvaloniaProperty.Register<SettingsLinkRow, ICommand?>(nameof(Command));

    /// <summary>
    /// ctor
    /// </summary>
    public SettingsLinkRow()
    {
        InitializeComponent();
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? LinkText
    {
        get => GetValue(LinkTextProperty);
        set => SetValue(LinkTextProperty, value);
    }

    public ICommand? Command
    {
        get => GetValue(CommandProperty);
        set => SetValue(CommandProperty, value);
    }
}
