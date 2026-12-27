using AmneziaGeo.Ui.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Threading;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class CatalogueScrollTests
{
    [Theory]
    [InlineData(420, 920)]
    [InlineData(900, 240)]
    public void CardStartsAtTopAndBackRestoresCatalogue(double width, double y)
    {
        var catalogue = new Border { Height = 1800 };
        var settings = new Border { Height = 900, IsVisible = false };
        var content = new Panel { Children = { catalogue, settings } };
        var scroll = new ScrollContentPresenter { Content = content, CanVerticallyScroll = true };
        scroll.UpdateChild();
        CatalogueScroll.Preserve(catalogue, () => scroll);
        Layout(scroll, width);
        Assert.Equal(1800, scroll.Extent.Height);
        var position = new Vector(0, y);
        scroll.Offset = position;
        Assert.Equal(position, scroll.Offset);

        catalogue.IsVisible = false;
        settings.IsVisible = true;
        Layout(scroll, width);
        Assert.Equal(900, scroll.Extent.Height);
        Assert.Equal(default, scroll.Offset);

        scroll.Offset = new Vector(0, 170);
        Assert.Equal(170, scroll.Offset.Y);
        settings.IsVisible = false;
        catalogue.IsVisible = true;
        Layout(scroll, width);
        Assert.Equal(position, scroll.Offset);
    }

    private static void Layout(ScrollContentPresenter scroll, double width)
    {
        var size = new Size(width, 600);
        var area = new Rect(size);
        scroll.Child!.InvalidateMeasure();
        scroll.InvalidateMeasure();
        scroll.Measure(size);
        scroll.Arrange(area);
        scroll.Dispatcher.RunJobs(DispatcherPriority.Loaded);
    }
}
