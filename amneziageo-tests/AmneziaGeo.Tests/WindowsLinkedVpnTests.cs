using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class WindowsLinkedVpnTests
{
    private static readonly LinkedVpnNode Reserve = new("second", "vpn.example.net", 443, false);
    private const string Presented = """
        [Interface]
        PrivateKey = device-secret
        Address = 10.77.0.2/32
        DNS = 10.77.0.1
        RekeyAfterTime = 180
        HeaderProtectionKey = header-secret
        [Peer]
        PublicKey = server-key
        PresharedKey = peer-secret
        Endpoint = vpn.example.net:443
        AllowedIPs = 0.0.0.0/0
        """;

    [Fact]
    public async Task TunnelReportsItsPublicProbeParametersAndGuardButNoSecrets()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var name = "vpn-test-" + Guid.NewGuid().ToString("N");
        var dial = Presented.Replace("vpn.example.net", "192.0.2.15", StringComparison.Ordinal);
        var peer = TunnelRunner.DescribePeer(Reserve.Id, Presented, dial);
        Assert.False(peer.Guarded);
        var reply = JsonSerializer.Serialize(peer with { Guarded = true });
        Assert.DoesNotContain("secret", reply, StringComparison.OrdinalIgnoreCase);
        var server = RuntimeSnapshotPipe.ServeAsync(name, (op, _) =>
            Task.FromResult(op == RuntimeSnapshotPipe.OpGuardedVpnPeer ? reply : "null"), NullLogger.Instance, stop.Token);
        try
        {
            var pid = (uint)Environment.ProcessId;
            var wrongPid = pid + 1;
            var rejected = await RuntimeSnapshotPipe.ReadVpnPeerAsync(
                name, wrongPid, true, NullLogger.Instance, stop.Token).ConfigureAwait(false);
            Assert.Null(rejected);

            var received = await RuntimeSnapshotPipe.ReadVpnPeerAsync(
                name, pid, true, NullLogger.Instance, stop.Token).ConfigureAwait(false);
            Assert.NotNull(received);
            Assert.True(received.Guarded);
            Assert.True(ConfigRunner.Matches(received, Reserve));
            Assert.Equal("vpn.example.net:443", received.Endpoint);
            Assert.Equal("server-key", received.PublicKey);
            Assert.Equal("10.77.0.2/32", Assert.Single(received.Addresses));
            Assert.Equal("10.77.0.1", Assert.Single(received.Dns));
            Assert.Equal(180, received.RekeySeconds);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await server.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken).ConfigureAwait(false);
        }
    }

    [Fact]
    public void ActiveNodeBelongsOnlyToTheConnectedProfile()
    {
        var control = new AgentControl();
        var primary = new VpnPriorityEntry("original", "home.example", 51820);
        var reserve = new VpnPriorityEntry(Reserve.Id, Reserve.Host, Reserve.Port);

        control.SetConnected(true, "first", primary);
        Assert.Equal(primary, control.ActiveVpnNodeFor("first"));
        Assert.Null(control.ActiveVpnNodeFor("second"));

        control.SetConnected(true, "first", reserve);
        Assert.Equal(reserve, control.ActiveVpnNodeFor("first"));
        control.SetConnected(false);
        Assert.Null(control.ActiveVpnNodeFor("first"));

        control.SetConnected(true, "second", primary);
        Assert.Null(control.ActiveVpnNodeFor("first"));
        Assert.Equal(primary, control.ActiveVpnNodeFor("second"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateOfferCannotConfirmAReplacementSessionWithTheSameName(bool switched)
    {
        var ct = TestContext.Current.CancellationToken;
        var control = new AgentControl();
        control.SetConnected(true, "first");
        var old = new TaskCompletionSource<VpnPriorityEntry?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = control.ConfirmOriginalAsync("first", _ => old.Task, ct);
        Assert.False(waiting.IsCompleted);
        control.SetConnected(false);
        var current = switched ? new VpnPriorityEntry(Reserve.Id, Reserve.Host, Reserve.Port) : null;
        control.SetConnected(true, "first", current);
        var status = control.StatusToken;
        var previous = new VpnPriorityEntry(LinkedVpn.Original, "home.example", 51820);
        old.SetResult(previous);
        await waiting.ConfigureAwait(false);
        Assert.False(status.IsCancellationRequested);
        var actual = control.ActiveVpnNodeFor("first");
        Assert.Equal(current, actual);
    }

    [Fact]
    public async Task CancelledOfferDoesNotPublishToAStillConnectedProfile()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var control = new AgentControl();
        control.SetConnected(true, "first");
        var status = control.StatusToken;
        var response = new TaskCompletionSource<VpnPriorityEntry?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = control.ConfirmOriginalAsync("first", _ => response.Task, stop.Token);
        await stop.CancelAsync().ConfigureAwait(false);
        var node = new VpnPriorityEntry(LinkedVpn.Original, "home.example", 51820);
        response.SetResult(node);
        await pending.ConfigureAwait(false);

        var active = control.ActiveVpnNodeFor("first");
        Assert.Null(active);
        Assert.False(status.IsCancellationRequested);
    }

    [Fact]
    public async Task ConfirmationUpdatesOnlyTheStatusOfTheRunningPeerOnce()
    {
        var ct = TestContext.Current.CancellationToken;
        var control = new AgentControl();
        control.SetTarget("first");
        control.SetRunning(true);
        control.SetConnected(true, "first");
        var status = control.StatusToken;
        var change = control.ChangeToken;
        var original = new VpnPriorityEntry(LinkedVpn.Original, "home.example", 51820);
        var accepted = Task.FromResult<VpnPriorityEntry?>(original);
        var missing = Task.FromResult<VpnPriorityEntry?>(null);
        await control.ConfirmOriginalAsync("second", _ => accepted, ct).ConfigureAwait(false);
        await control.ConfirmOriginalAsync("first", _ => missing, ct).ConfigureAwait(false);
        Assert.False(status.IsCancellationRequested);
        await control.ConfirmOriginalAsync("first", _ => accepted, ct).ConfigureAwait(false);
        Assert.True(status.IsCancellationRequested);
        var shown = control.ActiveVpnNodeFor("first");
        Assert.Equal(original, shown);
        var next = control.StatusToken;
        await control.ConfirmOriginalAsync("first", _ => throw new InvalidOperationException(), ct).ConfigureAwait(false);
        Assert.False(next.IsCancellationRequested);
        Assert.False(change.IsCancellationRequested);
        Assert.False(control.VpnNodeSwitch.IsCompleted);
        control.HoldTraffic();
        control.SetConnected(true, "first");
        var resumed = control.ActiveVpnNodeFor("first");
        Assert.Equal(original, resumed);
    }

    [Fact]
    public void StaleServiceOrWrongPeerCannotConfirmADial()
    {
        var peer = TunnelRunner.DescribePeer(Reserve.Id, Presented, Presented);
        Assert.False(ConfigRunner.Matches(peer, null));
        Assert.False(ConfigRunner.Matches(peer with { Id = "" }, Reserve));
        Assert.False(ConfigRunner.Matches(peer with { Id = "other" }, Reserve));
        Assert.False(ConfigRunner.Matches(peer with { Endpoint = "vpn.example.net:444" }, Reserve));
        Assert.False(ConfigRunner.Matches(peer with { Endpoint = "other.example.net:443" }, Reserve));
        Assert.False(ConfigRunner.Matches(peer with { PublicKey = null }, Reserve));
        Assert.False(ConfigRunner.Matches(peer with { Addresses = [] }, Reserve));
        Assert.True(ConfigRunner.Matches(peer with { Id = "" }, null));
        Assert.True(ConfigRunner.Matches(peer with { Endpoint = "[2001:db8::1]:443" },
            Reserve with { Host = "2001:db8::1" }));
    }

    [Fact]
    public async Task TransportHelloUsesOnlyTheAddressOfTheSelectedServer()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var point = new DnsEndPoint(Reserve.Host, ((IPEndPoint)listener.LocalEndpoint).Port);
        var wrong = TunnelEndpoint.Write("different.invalid", IPAddress.Loopback);
        await Assert.ThrowsAsync<IOException>(() => TunnelRunner.ConnectNodeAsync(point, wrong, timeout.Token).AsTask()).ConfigureAwait(false);
        Assert.False(listener.Pending());
        var dial = TunnelEndpoint.Write(point.Host, IPAddress.Loopback);
        using var connection = await TunnelRunner.ConnectNodeAsync(point, dial, timeout.Token).ConfigureAwait(false);
        using var accepted = await listener.AcceptTcpClientAsync(timeout.Token).ConfigureAwait(false);
        Assert.True(accepted.Connected);
    }
}
