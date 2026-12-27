using AmneziaGeo.Ui.Controls;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class CardFooterTests
{
    [Theory]
    [InlineData(402, 97, 224, 0)]
    [InlineData(320, 97, 148, 24)]
    [InlineData(280, 117, 148, 24)]
    [InlineData(270, 0, 148, 0)]
    public void FullBadgesFitBesideActionsAndKeepTheirPlaceDuringReordering(
        double width,
        double priorityWidth,
        double reorderWidth,
        double tagTop)
    {
        var priority = new Border { Width = priorityWidth, Height = 20, IsVisible = priorityWidth > 0, Margin = new Thickness(0, 0, 8, 0) };
        var profile = new Border { Width = 79, Height = 20 };
        var proxy = new Border { Width = 55, Height = 20 };
        var tags = new TagStrip { Children = { profile, proxy } };
        var labels = new WrapPanel { LineSpacing = 4, Children = { priority, tags } };
        var actions = new Border { Width = 72, Height = 29 };
        Grid.SetColumn(actions, 1);
        var footer = new CardFooter { Children = { labels, actions } };
        var reorder = new Border { Width = reorderWidth, Height = 29, IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right };
        var area = new Panel { Children = { footer, reorder } };
        var inner = width - 24;
        Layout(area, inner);

        Assert.Equal(79, profile.Bounds.Width);
        Assert.Equal(55, proxy.Bounds.Width);
        Assert.Equal(tagTop, tags.Bounds.Y);
        Assert.True(tags.Bounds.Right + 8 <= actions.Bounds.X);
        Assert.Equal(inner, actions.Bounds.Right);
        var height = area.DesiredSize.Height;

        footer.SetReordering(true);
        reorder.IsVisible = true;
        Layout(area, inner);

        Assert.Equal(0, footer.Opacity);
        Assert.False(footer.IsEnabled);
        Assert.False(footer.IsHitTestVisible);
        Assert.Equal(height, area.DesiredSize.Height);
        Assert.Equal(inner, reorder.Bounds.Right);
        Assert.True(reorder.Bounds.Left >= 0);

        footer.SetReordering(false);
        reorder.IsVisible = false;
        Layout(area, inner);

        Assert.Equal(1, footer.Opacity);
        Assert.True(footer.IsEnabled);
        Assert.True(footer.IsHitTestVisible);
        Assert.Equal(height, area.DesiredSize.Height);
        Assert.Equal(tagTop, tags.Bounds.Y);
    }

    private static void Layout(Panel area, double width)
    {
        var size = new Size(width, 120);
        area.InvalidateMeasure();
        area.Measure(size);
        var bounds = new Rect(0, 0, width, area.DesiredSize.Height);
        area.Arrange(bounds);
    }
}
