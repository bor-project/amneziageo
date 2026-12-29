using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Строка настройки: подпись слева, тумблер справа, описание под подписью.
/// </summary>
internal sealed partial class SettingSwitchRow : UserControl
{
    public static readonly StyledProperty<string?> LabelProperty =
        AvaloniaProperty.Register<SettingSwitchRow, string?>(nameof(Label));

    public static readonly StyledProperty<string?> DescriptionProperty =
        AvaloniaProperty.Register<SettingSwitchRow, string?>(nameof(Description));

    public static readonly StyledProperty<bool> IsCheckedProperty =
        AvaloniaProperty.Register<SettingSwitchRow, bool>(nameof(IsChecked), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> SwitchEnabledProperty =
        AvaloniaProperty.Register<SettingSwitchRow, bool>(nameof(SwitchEnabled), true);

    public static readonly StyledProperty<bool> HeadingProperty =
        AvaloniaProperty.Register<SettingSwitchRow, bool>(nameof(Heading));

    public static readonly StyledProperty<string?> SwitchTipProperty =
        AvaloniaProperty.Register<SettingSwitchRow, string?>(nameof(SwitchTip));

    public static readonly StyledProperty<object?> ActionContentProperty =
        AvaloniaProperty.Register<SettingSwitchRow, object?>(nameof(ActionContent));

    public object? ActionContent
    {
        get => GetValue(ActionContentProperty);
        set => SetValue(ActionContentProperty, value);
    }

    public static readonly StyledProperty<object?> MarkProperty =
        AvaloniaProperty.Register<SettingSwitchRow, object?>(nameof(Mark));

    /// <summary>
    /// ctor
    /// </summary>
    public SettingSwitchRow()
    {
        InitializeComponent();
    }

    public string? Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public string? Description
    {
        get => GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public bool IsChecked
    {
        get => GetValue(IsCheckedProperty);
        set => SetValue(IsCheckedProperty, value);
    }

    public bool SwitchEnabled
    {
        get => GetValue(SwitchEnabledProperty);
        set => SetValue(SwitchEnabledProperty, value);
    }

    /// <summary>
    /// Подсказка тумблера, видная и у недоступного.
    /// </summary>
    public string? SwitchTip
    {
        get => GetValue(SwitchTipProperty);
        set => SetValue(SwitchTipProperty, value);
    }

    /// <summary>
    /// Знак после подписи.
    /// </summary>
    public object? Mark
    {
        get => GetValue(MarkProperty);
        set => SetValue(MarkProperty, value);
    }

    /// <summary>
    /// Подаёт подпись как заголовок раздела, а не как строку внутри него.
    /// </summary>
    public bool Heading
    {
        get => GetValue(HeadingProperty);
        set => SetValue(HeadingProperty, value);
    }

    // Tapping the label toggles the switch, so the whole row is the target, not the knob alone.
    private void OnLabelTapped(object? sender, TappedEventArgs e)
    {
        if (SwitchEnabled)
        {
            IsChecked = !IsChecked;
        }
    }
}
