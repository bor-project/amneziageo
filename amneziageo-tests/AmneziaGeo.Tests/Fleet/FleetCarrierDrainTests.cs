using System.Net;
using System.Net.NetworkInformation;
using AmneziaGeo.Windows.App;
using Xunit;
using CarrierAdapter = AmneziaGeo.Windows.App.RouteManager.CarrierAdapter;
using CarrierPreference = AmneziaGeo.Windows.App.RouteManager.CarrierPreference;
using CarrierRange = AmneziaGeo.Windows.App.RouteManager.CarrierRange;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetCarrierDrainTests
{
    [Theory]
    [InlineData(2, "0.0.0.0", "128.0.0.0")]
    [InlineData(23, "::", "8000::")]
    public void ChangesOnlyThePreviousPairUntilRelease(ushort family, string low, string high)
    {
        var pair = new Pair(family, low, high);
        using (var preference = pair.Acquire())
        {
            Assert.Equal(7u, pair.Routes[pair.Low]);
            Assert.Equal(7u, pair.Routes[pair.High]);
            Assert.Equal(1u, pair.Routes[pair.NewLow]);
            Assert.Equal(1u, pair.Routes[pair.NewHigh]);
        }

        Assert.Equal(0u, pair.Routes[pair.Low]);
        Assert.Equal(0u, pair.Routes[pair.High]);
    }

    [Fact]
    public void MissingOrCustomRoutesLeaveBothHalvesAlone()
    {
        var pair = new Pair();
        pair.Routes.Remove(pair.NewHigh);
        using var incomplete = pair.Acquire();
        Assert.Equal(0, pair.Writes);
        pair.Routes[pair.NewHigh] = 1;
        pair.Routes[pair.High] = 40;
        using var custom = pair.Acquire();
        Assert.Equal(0, pair.Writes);
    }

    [Fact]
    public void ABetterIncomingMetricRequiresNoWrites()
    {
        var pair = new Pair();
        using var preference = pair.Preference();
        preference.Prefer(pair.NewLow.Adapter, pair.Low.Adapter);
        Assert.Equal(0, pair.Writes);
    }

    [Fact]
    public void AFailedSecondWriteRollsBackTheFirst()
    {
        var pair = new Pair { FailHigh = true };
        using var preference = pair.Acquire();
        Assert.Equal(2, pair.Writes);
        Assert.Equal(0u, pair.Routes[pair.Low]);
        Assert.Equal(0u, pair.Routes[pair.High]);
    }

    [Fact]
    public void ReleaseDoesNotRecreateGoneRoutesOrOverwriteAnotherOwner()
    {
        var pair = new Pair();
        using (var preference = pair.Acquire())
        {
            pair.Routes.Remove(pair.Low);
            pair.Routes[pair.High] = 43;
        }

        Assert.DoesNotContain(pair.Low, pair.Routes.Keys);
        Assert.Equal(43u, pair.Routes[pair.High]);
    }

    [Theory]
    [InlineData("198.18.11.20", TcpState.Established, 2)]
    [InlineData("::ffff:198.18.11.20", TcpState.SynSent, 2)]
    [InlineData("fd00::7", TcpState.SynReceived, 2)]
    [InlineData("fd00::7", TcpState.TimeWait, 1)]
    [InlineData("10.0.0.2", TcpState.Established, 1)]
    public async Task DrainWaitsOnlyForTheOriginalConnections(
        string source,
        TcpState state,
        int expected)
    {
        var ipv4 = IPAddress.Parse("198.18.11.20");
        var ipv6 = IPAddress.Parse("fd00::7");
        var hosts = new HashSet<IPAddress> { ipv4, ipv6 };
        var address = IPAddress.Parse(source);
        var first = new Connection(address, 54320, state);
        var later = new Connection(address, 54321, TcpState.Established);
        var reads = 0;
        var ct = TestContext.Current.CancellationToken;
        await TunnelRunner.DrainAsync(hosts, Read, ct, local: true).ConfigureAwait(false);
        Assert.Equal(expected, reads);

        TcpConnectionInformation[] Read()
        {
            reads++;
            return reads == 1 ? [first] : [later];
        }
    }

    [Fact]
    public async Task CancellationRestoresMetricsBeforeReturning()
    {
        var pair = new Pair();
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        var address = IPAddress.Parse("198.18.11.20");
        var hosts = new HashSet<IPAddress> { address };
        var socket = new Connection(address, 54320, TcpState.Established);
        var pending = DrainAsync();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
        Assert.Equal(0u, pair.Routes[pair.Low]);
        Assert.Equal(0u, pair.Routes[pair.High]);

        async Task DrainAsync()
        {
            using var preference = pair.Acquire();
            await TunnelRunner.DrainAsync(hosts, () => [socket], ct, local: true).ConfigureAwait(false);
        }
    }

    private sealed class Pair
    {
        public CarrierRange Low { get; }
        public CarrierRange High { get; }
        public CarrierRange NewLow { get; }
        public CarrierRange NewHigh { get; }
        public Dictionary<CarrierRange, uint> Routes { get; } = [];
        public bool FailHigh { get; init; }
        public int Writes { get; private set; }

        /// <summary>
        /// ctor
        /// </summary>
        public Pair(
            ushort family = 2,
            string low = "0.0.0.0",
            string high = "128.0.0.0")
        {
            var outgoing = new CarrierAdapter(family, 3, 300, 5);
            var incoming = new CarrierAdapter(family, 4, 400, 10);
            var first = IPAddress.Parse(low);
            var second = IPAddress.Parse(high);
            Low = new CarrierRange(outgoing, first);
            High = new CarrierRange(outgoing, second);
            NewLow = new CarrierRange(incoming, first);
            NewHigh = new CarrierRange(incoming, second);
            Routes[Low] = 0;
            Routes[High] = 0;
            Routes[NewLow] = 1;
            Routes[NewHigh] = 1;
        }

        public CarrierPreference Acquire()
        {
            var preference = Preference();
            preference.Prefer(Low.Adapter, NewLow.Adapter);
            return preference;
        }

        public CarrierPreference Preference() => new(Read, Change);

        private uint? Read(CarrierRange key) => Routes.TryGetValue(key, out var metric) ? metric : null;

        private bool Change(CarrierRange key, uint expected, uint metric)
        {
            if (FailHigh && key == High || Read(key) != expected)
            {
                return false;
            }

            Writes++;
            Routes[key] = metric;
            return true;
        }
    }

    private sealed class Connection : TcpConnectionInformation
    {
        /// <summary>
        /// ctor
        /// </summary>
        public Connection(
            IPAddress address,
            int port,
            TcpState state)
        {
            LocalEndPoint = new IPEndPoint(address, port);
            State = state;
        }

        public override IPEndPoint LocalEndPoint { get; }
        public override IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 443);
        public override TcpState State { get; }
    }
}
