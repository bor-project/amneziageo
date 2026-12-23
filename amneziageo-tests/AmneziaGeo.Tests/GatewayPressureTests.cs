using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayPressureTests
{
    private readonly List<(ProtectionIssue Issue, int Code)> _reports = [];
    private readonly GatewayPressure _pressure;

    /// <summary>
    /// ctor
    /// </summary>
    public GatewayPressureTests()
    {
        _pressure = new GatewayPressure(NullLogger.Instance, Report);
        _pressure.Started(0);
    }

    private void Report(ProtectionIssue issue, int code)
    {
        _reports.Add((issue, code));
    }

    [Fact]
    public void RecurringReturnsWarnOnceAndClearWithoutBlamingSecuritySoftware()
    {
        _pressure.Sample(5000, 0, 1, recurringReturns: true);
        _pressure.Sample(10000, 0, 1, recurringReturns: true);
        Assert.Single(_reports);
        Assert.Equal((ProtectionIssue.GatewayLoop, 0), _reports[0]);

        var check = new WindowsProtection();
        check.Gateway(ProtectionIssue.GatewayLoop, 0);
        var warning = WindowsProtection.Resolve("office", check.Current, "Kaspersky");
        Assert.NotNull(warning);
        Assert.Equal(ProtectionIssue.GatewayLoop, warning.Issue);
        Assert.Null(warning.Product);

        _pressure.Sample(15000, 0, 1);
        _pressure.Sample(20000, 0, 1);
        Assert.Equal(2, _reports.Count);
        Assert.Equal((ProtectionIssue.None, 0), _reports[1]);
    }

    [Fact]
    public void OtherFaultsRemainVisibleWhenReturnsStop()
    {
        _pressure.Sample(5000, 0, 1, sendDenied: true, recurringReturns: true);
        _pressure.Sample(10000, 0, 1, sendDenied: true);
        Assert.Equal(ProtectionIssue.GatewayLoop, _reports[0].Issue);
        Assert.Equal(ProtectionIssue.InterferenceSuspected, _reports[1].Issue);
        _pressure.Sample(15000, 5000, 2048, recurringReturns: true);
        _pressure.Sample(20000, 10000, 2048, recurringReturns: true);
        _pressure.Sample(25000, 15000, 2048);
        Assert.Equal(ProtectionIssue.GatewayLoop, _reports[2].Issue);
        Assert.Equal(ProtectionIssue.GatewayOverload, _reports[3].Issue);
    }

    [Fact]
    public void ReportsBothThresholdsAfterThreeIntervalsAndClearsAfterTwoCoolSamples()
    {
        _pressure.Sample(5000, 3750, 1024);
        _pressure.Sample(10000, 7500, 1024);
        Assert.Empty(_reports);
        _pressure.Sample(15000, 11250, 1024);
        _pressure.Sample(20000, 16250, 8192);
        _pressure.Sample(25000, 16250, 8192);
        Assert.Single(_reports);
        Assert.Equal((ProtectionIssue.GatewayOverload, 0), _reports[0]);

        _pressure.Sample(30000, 16250, 0);
        _pressure.Sample(35000, 16250, 0);
        Assert.Equal(2, _reports.Count);
        Assert.Equal((ProtectionIssue.None, 0), _reports[1]);
    }

    [Theory]
    [InlineData(3749, 8192)]
    [InlineData(5000, 1023)]
    public void NeitherCpuNorFlowCountAloneTriggersAWarning(int processorMs, int flows)
    {
        for (var index = 1; index <= 5; index++)
        {
            var now = 5000 * index;
            var cpu = processorMs * index;
            _pressure.Sample(now, cpu, flows);
        }

        Assert.Empty(_reports);
    }

    [Fact]
    public void ABriefSurgeAndAMissingSampleWindowDoNotAccumulate()
    {
        _pressure.Sample(5000, 22000, 8192);
        _pressure.Sample(10000, 44000, 8192);
        _pressure.Sample(15000, 44000, 8192);
        _pressure.Sample(20000, 66000, 8192);
        _pressure.Sample(45000, 90000, 8192);
        _pressure.Sample(50000, 112000, 8192);
        _pressure.Sample(55000, 134000, 8192);
        Assert.Empty(_reports);
    }

    [Fact]
    public void AReplacementProcessStartsWithFreshCounters()
    {
        _pressure.Sample(5000, 22000, 8192);
        _pressure.Sample(10000, 44000, 8192);
        _pressure.Sample(15000, 66000, 8192);
        _pressure.Exited(1, 20000);
        _pressure.Started(20000);
        _pressure.Sample(25000, 22000, 8192);
        _pressure.Sample(30000, 44000, 8192);
        Assert.Equal(2, _reports.Count);
        Assert.Equal((ProtectionIssue.None, 0), _reports[1]);
    }

    [Fact]
    public void RepeatedEarlyExitsOnlyRaiseSuspicionUntilTheNextLiveSample()
    {
        _pressure.Exited(1, 5000);
        _pressure.Started(5000);
        _pressure.Exited(0, 10000);
        _pressure.Started(10000);
        _pressure.Exited(1, 15000);
        Assert.Empty(_reports);
        _pressure.Started(15000);
        _pressure.Exited(1, 20000);
        _pressure.Started(20000);
        Assert.Single(_reports);
        Assert.Equal((ProtectionIssue.InterferenceSuspected, 1), _reports[0]);
        _pressure.Sample(25000, 0, 0);
        Assert.Equal((ProtectionIssue.None, 0), _reports[1]);
    }

    [Theory]
    [InlineData(5, ProtectionIssue.InterferenceSuspected)]
    [InlineData(225, ProtectionIssue.GatewayDenied)]
    public void RepeatedLaunchFailuresAreReportedOnceUntilShutdown(int code, ProtectionIssue expected)
    {
        var failure = new Win32Exception(code);
        _pressure.Failed(failure);
        _pressure.Failed(failure);
        Assert.Single(_reports);
        Assert.Equal((expected, code), _reports[0]);
        _pressure.Stopped();
        _pressure.Stopped();
        Assert.Equal(2, _reports.Count);
        Assert.Equal((ProtectionIssue.None, 0), _reports[1]);
    }

    [WindowsFact("Windows UDP send errors")]
    public void AccessDeniedIsReportedOncePerSampleAndClearedAfterRecovery()
    {
        var names = new HotspotNames();
        var outbound = new DirectProxyOutbound();
        using var relay = new HotspotProxy(names, outbound, NullLogger.Instance);
        var timeout = new SocketException(10060);
        relay.NoteSendDenial(timeout);
        var ordinary = relay.TakeSendDenial();
        Assert.False(ordinary);
        var refusal = new SocketException(10013);
        relay.NoteSendDenial(refusal);
        relay.NoteSendDenial(refusal);
        var denied = relay.TakeSendDenial();
        Assert.True(denied);
        var check = new WindowsProtection();
        var pressure = new GatewayPressure(NullLogger.Instance, check.Gateway);
        pressure.Started(0);
        pressure.Sample(5000, 10, 4, denied);
        var warning = check.Current;
        Assert.Equal(ProtectedComponent.Tunnel, warning.Component);
        Assert.Equal(ProtectionIssue.InterferenceSuspected, warning.Issue);
        var matched = WindowsProtection.Resolve("one", warning, "Kaspersky");
        Assert.Equal(ProtectionIssue.NetworkDenied, matched?.Issue);
        var recovered = relay.TakeSendDenial();
        Assert.False(recovered);
        pressure.Sample(10000, 50, 4, recovered);
        Assert.False(check.Current.Pending);
    }

    [WindowsFact("The UDP relay uses SIO_UDP_CONNRESET")]
    public Task CountsFlowsAcrossAssociationsAndReleasesThemOnClose() => VerifyFlowsAsync();

    private static async Task VerifyFlowsAsync()
    {
        var names = new HotspotNames();
        var outbound = new DirectProxyOutbound();
        using var proxy = new HotspotProxy(names, outbound, NullLogger.Instance);
        var started = proxy.Start();
        Assert.True(started);

        using var timeout = new CancellationTokenSource(10000);
        var token = timeout.Token;
        using var first = new TcpClient();
        using var second = new TcpClient();
        await SendAsync(first, proxy.Port, token).ConfigureAwait(false);
        await SendAsync(second, proxy.Port, token).ConfigureAwait(false);
        await WaitForFlowsAsync(proxy, 2, token).ConfigureAwait(false);
        first.Close();
        await WaitForFlowsAsync(proxy, 1, token).ConfigureAwait(false);
        second.Close();
        await WaitForFlowsAsync(proxy, 0, token).ConfigureAwait(false);
    }

    private static async Task WaitForFlowsAsync(
        HotspotProxy proxy,
        int expected,
        CancellationToken token)
    {
        while (proxy.UdpFlows != expected)
        {
            await Task.Delay(20, token).ConfigureAwait(false);
        }
    }

    private static async Task SendAsync(
        TcpClient control,
        int port,
        CancellationToken token)
    {
        await control.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
        var stream = control.GetStream();
        var greeting = new byte[] { 5, 1, 0 };
        var accepted = new byte[2];
        await stream.WriteAsync(greeting, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(accepted, token).ConfigureAwait(false);
        var associate = new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 };
        var reply = new byte[10];
        await stream.WriteAsync(associate, token).ConfigureAwait(false);
        await stream.ReadExactlyAsync(reply, token).ConfigureAwait(false);
        Assert.Equal(0, reply[1]);

        var relayPort = (reply[8] << 8) | reply[9];
        var relay = new IPEndPoint(IPAddress.Loopback, relayPort);
        var local = new IPEndPoint(IPAddress.Loopback, 0);
        using var listener = new UdpClient(local);
        using var sender = new UdpClient(local);
        var destination = (IPEndPoint)listener.Client.LocalEndPoint!;
        var request = new byte[] { 0, 0, 0, 1, 127, 0, 0, 1, (byte)(destination.Port >> 8), (byte)destination.Port, 1 };
        await sender.SendAsync(request, relay, token).ConfigureAwait(false);
        await listener.ReceiveAsync(token).ConfigureAwait(false);
    }
}
