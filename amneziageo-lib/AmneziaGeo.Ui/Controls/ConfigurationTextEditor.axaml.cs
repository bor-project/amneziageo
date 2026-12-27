using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;

namespace AmneziaGeo.Ui.Controls;

internal sealed partial class ConfigurationTextEditor : UserControl
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<ConfigurationTextEditor, string?>(nameof(Text), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<ConfigurationTextEditor, bool>(nameof(IsReadOnly));

    /// <summary>
    /// ctor
    /// </summary>
    public ConfigurationTextEditor()
    {
        InitializeComponent();
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public bool IsReadOnly
    {
        get => GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }
}
