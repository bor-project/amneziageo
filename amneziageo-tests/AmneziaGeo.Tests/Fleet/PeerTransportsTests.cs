using System.Net;
using System.Text.Json;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class PeerTransportsTests
{
    [Fact]
    public void ReportsPinnedSocketsWithoutProfileFields()
    {
        var first = new Uri("vless://fixture@server.test:443?security=reality");
        var alias = new Uri("vless://other.test:443");
        var second = new Uri("vless://second.test:8443");
        var unsupported = new Uri("vless://unresolved.test:443");
        var servers = new Dictionary<Uri, string>
        {
            [first] = "192.0.2.1",
            [alias] = "192.0.2.1",
            [second] = "2001:db8::1",
            [unsupported] = "unresolved.test",
        };

        var json = PeerTransports.DescribeXray(servers);
        var report = JsonSerializer.Deserialize<PeerTransports>(json);
        Assert.NotNull(report);
        Assert.Equal(PeerEngine.Xray, report.Engine);
        var expected = new[] { "192.0.2.1:443", "[2001:db8::1]:8443" };
        Assert.Equal(expected, report.Servers);
    }

    [Fact]
    public async Task ReconcilesOnlyLivePeersAndTheirCurrentPorts()
    {
        var primary = new PeerTransports(PeerEngine.Xray, ["192.0.2.1:443", "192.0.2.1:8443"]);
        var backup = new PeerTransports(PeerEngine.Xray, ["192.0.2.1:443", "invalid", "192.0.2.1:0"]);
        var all = new[] { "one", "two", "offline", "awg" };
        var remaining = new[] { "two", "offline", "awg" };
        var token = TestContext.Current.CancellationToken;

        var both = await PeerTransports.ReadAsync(all, ReadAsync, token).ConfigureAwait(false);
        var afterStop = await PeerTransports.ReadAsync(remaining, ReadAsync, token).ConfigureAwait(false);
        var empty = await PeerTransports.ReadAsync([], ReadAsync, token).ConfigureAwait(false);
        var first = IPEndPoint.Parse(primary.Servers[0]);
        var second = IPEndPoint.Parse(primary.Servers[1]);
        var shared = new PeerTransport(PeerEngine.Xray, first);
        var unique = new PeerTransport(PeerEngine.Xray, second);
        Assert.Equal(2, both.Count);
        Assert.Contains(shared, both);
        Assert.Contains(unique, both);
        var actual = Assert.Single(afterStop);
        Assert.Equal(shared, actual);
        Assert.Empty(empty);

        Task<PeerTransports?> ReadAsync(string peer, CancellationToken ct)
        {
            Assert.Equal(token, ct);
            var result = peer switch
            {
                "one" => primary,
                "two" => backup,
                "awg" => new PeerTransports(PeerEngine.AmneziaWG, []),
                _ => null,
            };
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task SameAddressPreservesBothEnginesAndDropsUnknownKind()
    {
        var address = IPAddress.Parse("192.0.2.2");
        var json = PeerTransports.DescribeAmnezia(address, 443);
        var awg = JsonSerializer.Deserialize<PeerTransports>(json);
        Assert.NotNull(awg);
        var xray = new PeerTransports(PeerEngine.Xray, awg.Servers);
        var unknown = new PeerTransports(default, awg.Servers);
        var peers = new[] { "awg", "xray", "unknown" };
        var token = TestContext.Current.CancellationToken;

        var result = await PeerTransports.ReadAsync(peers, ReadAsync, token).ConfigureAwait(false);
        var endpoint = new IPEndPoint(address, 443);
        var first = new PeerTransport(PeerEngine.AmneziaWG, endpoint);
        var second = new PeerTransport(PeerEngine.Xray, endpoint);
        Assert.Equal(2, result.Count);
        Assert.Contains(first, result);
        Assert.Contains(second, result);

        Task<PeerTransports?> ReadAsync(string peer, CancellationToken ct)
        {
            var reply = peer switch
            {
                "awg" => awg,
                "xray" => xray,
                _ => unknown,
            };
            return Task.FromResult<PeerTransports?>(reply);
        }
    }

    [Fact]
    public async Task CancellationPreventsApplyingLateReplies()
    {
        using var source = new CancellationTokenSource();
        var token = source.Token;
        var peers = new[] { "backup" };
        var read = PeerTransports.ReadAsync(peers, CancelAsync, token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read).ConfigureAwait(false);

        Task<PeerTransports?> CancelAsync(string peer, CancellationToken ct)
        {
            source.Cancel();
            return Task.FromResult<PeerTransports?>(null);
        }
    }
}
