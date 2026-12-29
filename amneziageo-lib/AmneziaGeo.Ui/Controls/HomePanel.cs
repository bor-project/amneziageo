using Avalonia;
using Avalonia.Controls;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Размещает кнопку подключения, параметры и версию на главном экране.
/// </summary>
internal sealed class HomePanel : Panel
{
    private const double MinimumDiameter = 88;

    internal bool FitPower { get; init; } = UiPlatform.HandScale != 1 && !UiPlatform.IsTelevision;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Children is not [var power, var settings, var version])
        {
            return default;
        }

        settings.Measure(availableSize);
        version.Measure(availableSize);
        var reserved = settings.DesiredSize.Height + version.DesiredSize.Height;
        var remaining = MinHeight - reserved;
        var limit = FitPower ? Math.Max(MinimumDiameter, remaining) : double.PositiveInfinity;
        var powerSize = new Size(availableSize.Width, limit);
        power.Measure(powerSize);

        var width = Math.Max(settings.DesiredSize.Width, version.DesiredSize.Width);
        width = Math.Max(width, power.DesiredSize.Width);
        var height = reserved + power.DesiredSize.Height;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Children is not [var power, var settings, var version])
        {
            return finalSize;
        }

        var width = finalSize.Width;
        var bottom = finalSize.Height - version.DesiredSize.Height;
        var height = power.DesiredSize.Height + settings.DesiredSize.Height;
        var top = (bottom - height) / 2;
        var powerBounds = new Rect(0, top, width, power.DesiredSize.Height);
        var settingsBounds = new Rect(0, powerBounds.Bottom, width, settings.DesiredSize.Height);
        var versionBounds = new Rect(0, bottom, width, version.DesiredSize.Height);
        power.Arrange(powerBounds);
        settings.Arrange(settingsBounds);
        version.Arrange(versionBounds);
        return finalSize;
    }
}
