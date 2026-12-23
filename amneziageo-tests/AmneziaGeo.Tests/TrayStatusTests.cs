using System.IO.Pipes;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class TrayStatusTests
{
    [Theory]
    [InlineData(false, false, -1)]
    [InlineData(false, true, -1)]
    [InlineData(true, false, 30000)]
    [InlineData(true, true, 2000)]
    public void OnlyFullReadersNeedFrequentUpdates(
        bool running,
        bool window,
        int milliseconds)
    {
        var actual = StatusPipeServer.NextRefresh(running, window);
        var expected = TimeSpan.FromMilliseconds(milliseconds);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void MetricsStayAvailableWithoutSignallingTheTray()
    {
        var control = new AgentControl();
        control.SetRunning(true);
        var status = control.StatusToken;
        var reading = new LinkReading(100000, 200000, 1);
        control.SetLink(reading);
        control.SetHandshakeAge(45);
        Assert.Equal(45, control.HandshakeAge);
        Assert.Same(reading, control.Link);
        Assert.False(status.IsCancellationRequested);
        control.SetRunning(false);
        Assert.True(status.IsCancellationRequested);
    }

    [Theory]
    [InlineData("two", "one", "two")]
    [InlineData("gone", "two", "two")]
    [InlineData("", "", "one")]
    [InlineData(null, "one", "one")]
    public void TrayAndWindowUseTheSameServer(
        string? selected,
        string primary,
        string expected)
    {
        var first = new FleetEntry("one", "neutral");
        var second = new FleetEntry("two", "neutral");
        var fleet = new FleetSnapshot([first, second], primary);
        var actual = FleetStatusBroker.SelectedServer(selected, ["one", "two"], fleet);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public Task ReconnectingGetsFreshStateAndCommandsAreNeverDeduplicated() => CheckPipeAsync();

    private static async Task CheckPipeAsync()
    {
        var timeout = TimeSpan.FromSeconds(5);
        using var limit = new CancellationTokenSource(timeout);
        var ct = limit.Token;
        var name = $"tray-tests-{Guid.NewGuid():N}";
        for (var i = 0; i < 2; i++)
        {
            using var server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
            using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
            var accepting = server.WaitForConnectionAsync(ct);
            await client.ConnectAsync(ct).ConfigureAwait(false);
            await accepting.ConfigureAwait(false);
            using var connection = new PipeConnection(server) { TrayOnly = true };
            using var reader = new StreamReader(client);

            var received = CheckLinesAsync(reader, ct);
            await connection.SendSnapshotAsync("on", 1, ct).ConfigureAwait(false);
            await connection.SendSnapshotAsync("on", 3, ct).ConfigureAwait(false);
            await connection.SendSnapshotAsync("stale", 2, ct).ConfigureAwait(false);
            await connection.SendAsync("ack", ct).ConfigureAwait(false);
            await connection.SendAsync("ack", ct).ConfigureAwait(false);
            await connection.SendSnapshotAsync("off", 4, ct).ConfigureAwait(false);
            await received.ConfigureAwait(false);
        }
    }

    private static async Task CheckLinesAsync(StreamReader reader, CancellationToken ct)
    {
        foreach (var expected in new[] { "on", "ack", "ack", "off" })
        {
            var actual = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            Assert.Equal(expected, actual);
        }
    }
}
