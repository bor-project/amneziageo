using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// A tunnel service that ends by itself leaves a code with the service manager, and the journal names it in words.
/// </summary>
public sealed class ServiceExitTests
{
    [Fact]
    public void ACleanStop_HasNoWords()
    {
        Assert.Equal(string.Empty, ServiceExit.Describe(0, 0));
    }

    [Fact]
    public void ACodeOfTheSystem_IsNamedByItsNumber()
    {
        Assert.StartsWith("error 87 (", ServiceExit.Describe(87, 0), StringComparison.Ordinal);
        Assert.StartsWith("error 1066 (", ServiceExit.Describe(1066, 0), StringComparison.Ordinal);
    }

    [Fact]
    public void ACodeOfTheEngine_IsNamedInTheWordsOfTheEngine()
    {
        Assert.Equal("engine error 3 (Unable to create Wintun interface)", ServiceExit.Describe(1066, 3));
        Assert.Equal("engine error 9 (Unable to set interface addresses, routes, dns, and/or interface settings)", ServiceExit.Describe(1066, 9));
    }

    [Fact]
    public void ACodeTheEngineDoesNotName_KeepsItsNumber()
    {
        Assert.Equal("engine error 40", ServiceExit.Describe(1066, 40));
    }

    [Theory]
    [InlineData(1066u, 3u, true)]
    [InlineData(1066u, 9u, false)]
    [InlineData(3u, 0u, false)]
    [InlineData(0u, 0u, false)]
    public void OnlyTheWintunServiceExitEnablesAQuickRetry(uint win32, uint specific, bool expected)
    {
        var wintunFailed = ServiceExit.IsWintunCreationFailure(win32, specific);
        Assert.Equal(expected, wintunFailed);
        if (expected)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), ConfigRunner.WintunRetryDelay(1, wintunFailed));
            Assert.Equal(TimeSpan.FromSeconds(2), ConfigRunner.WintunRetryDelay(2, wintunFailed));
        }
        else
        {
            Assert.Null(ConfigRunner.WintunRetryDelay(1, wintunFailed));
        }

        Assert.Null(ConfigRunner.WintunRetryDelay(3, wintunFailed));
    }

    [Fact]
    public void WintunEventKeepsTheAdapterGuidAndUntranslatedWindowsCodes()
    {
        var xml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
                <EventData>
                    <Data Name="DeviceInstanceId">SWD\Wintun\{C503A4CF-D371-2B43-A810-5428935A85D9}</Data>
                    <Data Name="Problem">0x1f</Data>
                    <Data Name="Status">0xc00002f0</Data>
                </EventData>
            </Event>
            """;
        var record = System.Xml.Linq.XElement.Parse(xml);
        var failure = WintunStartupEvents.Parse(record);
        Assert.NotNull(failure);
        Assert.Equal(Guid.Parse("C503A4CF-D371-2B43-A810-5428935A85D9"), failure.Adapter);
        Assert.Equal(0x1fu, failure.Problem);
        Assert.Equal(0xc00002f0u, failure.Status);
    }
}
