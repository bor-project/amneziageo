using Avalonia;
using Avalonia.Controls;

namespace AmneziaGeo.Ui.Controls;

/// <summary>
/// Размещает пары карточек с независимой высотой рядов.
/// </summary>
internal sealed class CatalogColumns : Panel
{
    internal const int Count = 2;

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = availableSize.Width / Count;
        var limit = new Size(width, double.PositiveInfinity);
        var widest = 0d;
        foreach (var child in Children)
        {
            child.Measure(limit);
            widest = Math.Max(widest, child.DesiredSize.Width);
        }

        var height = Layout(width, arrange: false);
        return new Size(widest * Count, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var width = finalSize.Width / Count;
        Layout(width, arrange: true);
        return finalSize;
    }

    private double Layout(double width, bool arrange)
    {
        var top = 0d;
        var height = 0d;
        for (var index = 0; index < Children.Count; index++)
        {
            var child = Children[index];
            var column = index % Count;
            var size = child.DesiredSize.Height;
            if (arrange)
            {
                var bounds = new Rect(column * width, top, width, size);
                child.Arrange(bounds);
            }

            height = Math.Max(height, size);
            if (column + 1 == Count || index + 1 == Children.Count)
            {
                top += height;
                height = 0;
            }
        }

        return top;
    }
}
