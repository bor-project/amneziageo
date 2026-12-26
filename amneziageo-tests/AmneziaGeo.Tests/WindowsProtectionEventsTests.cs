using System.Xml.Linq;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class WindowsProtectionEventsTests
{
    private const string Component = @"C:\Program Files\AmneziaGeo\wstunnel.exe";
    private const string Defender = "Microsoft-Windows-Windows Defender";
    private const string DefenderLog = Defender + "/Operational";
    private const string KasperskyLog = "Kaspersky Event Log";
    private static readonly DateTime Now = new(2026, 12, 22, 20, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Start = Now.AddSeconds(-5);

    [Theory]
    [InlineData(1126, ProtectionIssue.NetworkDenied, "Microsoft Defender")]
    [InlineData(1126, ProtectionIssue.LaunchDenied, null)]
    [InlineData(1126, ProtectionIssue.GatewayOverload, null)]
    [InlineData(1125, ProtectionIssue.NetworkDenied, null)]
    [InlineData(1116, ProtectionIssue.NetworkDenied, null)]
    public void NetworkBlockNeedsMatchingOperation(int id, ProtectionIssue issue, string? expected)
    {
        var record = Event(DefenderLog, Defender, id, """<Data Name="Process Name">C:\Program Files\AmneziaGeo\WSTUNNEL.EXE</Data>""");
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, issue);
        Assert.Equal(expected, product);
    }

    [Theory]
    [InlineData("2", "0x00000000", "Microsoft Defender")]
    [InlineData("3", "0x0", "Microsoft Defender")]
    [InlineData("10", "0", "Microsoft Defender")]
    [InlineData("6", "0", null)]
    [InlineData("9", "0", null)]
    [InlineData("10", "0x80070005", null)]
    public void RequiresCompletedDefenderAction(string action, string error, string? expected)
    {
        var data = $"""
            <Data Name="Path">file:_{Component}</Data>
            <Data Name="Action ID">{action}</Data>
            <Data Name="Error Code">{error}</Data>
            """;
        var record = Event(DefenderLog, Defender, 1117, data);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, ProtectionIssue.LaunchDenied);
        Assert.Equal(expected, product);
    }

    [Theory]
    [InlineData("Path", Component)]
    [InlineData("Process Name", "wstunnel.exe")]
    [InlineData("Process Name", @"D:\Other\wstunnel.exe")]
    [InlineData("Process Name", Component + ".backup")]
    [InlineData("Process Name", Component + " --options")]
    public void RejectsUnrelatedResources(string key, string value)
    {
        var data = $"""<Data Name="{key}">{value}</Data>""";
        var record = Event(DefenderLog, Defender, 1126, data);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, ProtectionIssue.NetworkDenied);
        Assert.Null(product);
    }

    [Theory]
    [InlineData(702, ProtectionIssue.LaunchDenied, "Kaspersky")]
    [InlineData(702, ProtectionIssue.NetworkDenied, null)]
    [InlineData(602, ProtectionIssue.NetworkDenied, "Kaspersky")]
    [InlineData(602, ProtectionIssue.LaunchDenied, null)]
    [InlineData(651, ProtectionIssue.InterferenceSuspected, null)]
    public void ChecksKasperskyBlockType(int id, ProtectionIssue issue, string? expected)
    {
        var data = """
            <Data>Application Name: wstunnel.exe
            Application Path: C:\Program Files\AmneziaGeo</Data>
            """;
        var record = Event(KasperskyLog, "avp", id, data);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, issue);
        Assert.Equal(expected, product);
    }

    [Theory]
    [InlineData("Application", "AVP", -1, "Kaspersky")]
    [InlineData(KasperskyLog, "avp", -4, "Kaspersky")]
    [InlineData("Application", "Other", -1, null)]
    [InlineData("System", "avp", -1, null)]
    [InlineData(KasperskyLog, "avp", -6, null)]
    [InlineData(KasperskyLog, "avp", 1, null)]
    public void NamesOnlyTheMatchingProviderDuringFailure(string channel, string provider, int seconds, string? expected)
    {
        var data = $"""<Data Name="GNRL_EA_PARAM_7">{Component}</Data>""";
        var record = Event(channel, provider, 702, data, seconds);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, ProtectionIssue.InterferenceSuspected);
        Assert.Equal(expected, product);
    }

    [Theory]
    [InlineData(@"Путь к программе: C:\Program Files\AmneziaGeo\wstunnel.exe", "Kaspersky")]
    [InlineData(@"Путь к программе: D:\Downloads\wstunnel.exe", null)]
    [InlineData(@"Имя приложения: wstunnel.exe", null)]
    [InlineData(@"Object: C:\Program Files\AmneziaGeo\wstunnel.exe", null)]
    [InlineData(@"Application Path: C:\Program Files\AmneziaGeo", null)]
    public void RequiresApplicationPathInClassicRecord(string detail, string? expected)
    {
        var data = $"<Data>{detail}</Data>";
        var record = Event(KasperskyLog, "avp", 602, data);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, ProtectionIssue.NetworkDenied);
        Assert.Equal(expected, product);
    }

    [Fact]
    public void RequiresEvidenceThatDefenderCompletedTheAction()
    {
        var data = $"""<Data Name="Action ID">2</Data><Data Name="Path">file:_{Component}</Data>""";
        var record = Event(DefenderLog, Defender, 1117, data);
        var product = WindowsProtectionEvents.Match(record, Component, Start, Now, ProtectionIssue.LaunchDenied);
        Assert.Null(product);
    }

    [Fact]
    public void IgnoresStaleEventEvenDuringLongSession()
    {
        var data = $"""<Data>Application Path: {Component}</Data>""";
        var record = Event(KasperskyLog, "avp", 602, data, -31);
        var old = Now.AddHours(-2);
        var product = WindowsProtectionEvents.Match(record, Component, old, Now, ProtectionIssue.NetworkDenied);
        Assert.Null(product);
    }

    private static XElement Event(
        string channel,
        string provider,
        int id,
        string data,
        int seconds = -1)
    {
        var time = Now.AddSeconds(seconds);
        var xml = $"""
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System>
                <Provider Name="{provider}"/>
                <EventID>{id}</EventID>
                <TimeCreated SystemTime="{time:O}"/>
                <Channel>{channel}</Channel>
              </System>
              <EventData>{data}</EventData>
            </Event>
            """;
        return XElement.Parse(xml);
    }
}
