using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Controls;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class HomePanelTests
{
    [Theory]
    [InlineData(507, 168, 507)]
    [InlineData(395, 115, 395)]
    [InlineData(368, 88, 368)]
    [InlineData(355, 88, 368)]
    public void PowerUsesTheHeightLeftByTheSettingsAndFooter(
        double viewport,
        double diameter,
        double extent)
    {
        var icon = new Border { Width = 168, Height = 168 };
        var power = new Viewbox { Child = icon, StretchDirection = Avalonia.Media.StretchDirection.DownOnly };
        var settings = new Border { Height = 255 };
        var version = new Border { Height = 25 };
        var panel = new HomePanel
        {
            FitPower = true,
            MinHeight = viewport,
            Children = { power, settings, version },
        };
        var available = new Size(240, double.PositiveInfinity);
        panel.Measure(available);
        var bounds = new Rect(panel.DesiredSize);
        panel.Arrange(bounds);

        Assert.Equal(extent, panel.DesiredSize.Height);
        Assert.Equal(diameter, power.DesiredSize.Width);
        Assert.Equal(diameter, power.DesiredSize.Height);
        Assert.Equal(power.Bounds.Bottom, settings.Bounds.Top);
        Assert.True(settings.Bounds.Bottom <= version.Bounds.Top);

        settings.Height = 120;
        settings.Measure(available);
        panel.Measure(available);
        Assert.Equal(168, power.DesiredSize.Height);
        Assert.Equal(viewport, panel.DesiredSize.Height);
    }

    [Fact]
    public void ConnectedColorsAreSharedAndProfileTagsStillIdentifyTheEngine()
    {
        using var agent = new NullAgentConnection();
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(agent, preferences);
        var awg = new ConfigEntry("office", "office.example:51820", true, ConnectionStatus.Connected, []);
        var snapshot = new StatusSnapshot("1", awg.Name, [awg], BoundStatus: awg.Status, SelectedTarget: awg.Name);
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
        var original = Assert.IsAssignableFrom<ConfigItemViewModel>(host.Home.ActiveConfig);
        var awgTag = Assert.Single(original.ProfileTags);
        Assert.True(awgTag.IsAmneziaWg);
        var power = host.Home.ConnectCircleBrush;
        var status = host.Home.ConnectStatusBrush;
        var dot = original.CardStatusBrush;

        var xray = awg with { Name = "east", IsXray = true };
        var changed = snapshot with
        {
            Configs = [xray],
            BoundTarget = xray.Name,
            SelectedTarget = xray.Name,
            SupportsXray = true,
        };
        host.Config.Apply(changed);
        host.Home.Apply(changed);
        var selected = Assert.IsAssignableFrom<ConfigItemViewModel>(host.Home.ActiveConfig);
        var xrayTag = Assert.Single(selected.ProfileTags);
        Assert.True(xrayTag.IsXray);
        Assert.Same(power, host.Home.ConnectCircleBrush);
        Assert.Same(status, host.Home.ConnectStatusBrush);
        Assert.Same(dot, selected.CardStatusBrush);
        Assert.Same(StatusLabels.ConnectedBrush, power);
    }
}
