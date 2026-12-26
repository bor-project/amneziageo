using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The proxy tab names the network of every pair of addresses once there is more than one pair: the network the
/// device serves and the Wi-Fi it joined. An agent that tells no places leaves the rows as they were.
/// </summary>
public sealed class ProxyEndpointCaptionsTests
{
    [Fact]
    public void TwoPairs_AreCaptionedByTheNetworksTheyBelongTo()
    {
        var rows = Rows(["10.147.73.185", "192.168.1.91"], [ProxyPlaces.Served, ProxyPlaces.Wifi]);

        Assert.Equal(["SOCKS5", "HTTP", "SOCKS5", "HTTP"], rows.Select(row => row.Label));
        Assert.Equal(["10.147.73.185:10808", "10.147.73.185:10809", "192.168.1.91:10808", "192.168.1.91:10809"], rows.Select(row => row.Value));
        Assert.Equal(Loc.Instance.Get("General_ProxyPlaceServed"), rows[0].Caption);
        Assert.Equal(Loc.Instance.Get("General_ProxyPlaceWifi"), rows[2].Caption);
        Assert.True(rows[0].HasCaption);
        Assert.True(rows[2].HasCaption);
    }

    [Fact]
    public void TheSecondRowOfAPair_CarriesNoCaption()
    {
        var rows = Rows(["10.147.73.185", "192.168.1.91"], [ProxyPlaces.Served, ProxyPlaces.Wifi]);

        Assert.False(rows[1].HasCaption);
        Assert.False(rows[3].HasCaption);
    }

    [Fact]
    public void OnePair_IsNotCaptioned()
    {
        var rows = Rows(["192.168.1.91"], [ProxyPlaces.Wifi]);

        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, row => row.HasCaption);
    }

    [Fact]
    public void AnAgentThatTellsNoPlaces_LeavesTheRowsWithoutCaptions()
    {
        var rows = Rows(["192.168.1.47", "10.0.0.5"], null);

        Assert.Equal(4, rows.Count);
        Assert.DoesNotContain(rows, row => row.HasCaption);
    }

    [Fact]
    public void ANetworkNothingIsToldOf_IsNotCaptioned()
    {
        var rows = Rows(["10.147.73.185", "192.168.1.60"], [ProxyPlaces.Served, ProxyPlaces.Unnamed]);

        Assert.True(rows[0].HasCaption);
        Assert.False(rows[2].HasCaption);
    }

    [Fact]
    public void FewerPlacesThanAddresses_CaptionWhatTheyName()
    {
        var rows = Rows(["10.147.73.185", "192.168.1.91"], [ProxyPlaces.Served]);

        Assert.True(rows[0].HasCaption);
        Assert.False(rows[2].HasCaption);
    }

    [Fact]
    public void WithNoAddressAtAll_TheLoopbackPairStandsWithoutACaption()
    {
        var rows = Rows([], []);

        Assert.Equal(["127.0.0.1:10808", "127.0.0.1:10809"], rows.Select(row => row.Value));
        Assert.DoesNotContain(rows, row => row.HasCaption);
    }

    [Fact]
    public void TheCaptions_AreWrittenInBothLanguages()
    {
        Assert.Equal("Раздача этого телефона", Loc.GetIn("ru", "General_ProxyPlaceServed"));
        Assert.Equal("Сеть Wi-Fi", Loc.GetIn("ru", "General_ProxyPlaceWifi"));
        Assert.Equal("This phone's hotspot", Loc.GetIn("en", "General_ProxyPlaceServed"));
        Assert.Equal("Wi-Fi network", Loc.GetIn("en", "General_ProxyPlaceWifi"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheClientCount_FollowsTheClientsUntilTheirLastConnectionCloses(bool anonymous)
    {
        var connections = new ConnectionsViewModel(new Silent());
        var since = DateTimeOffset.UtcNow;
        var first = new ProxyClientEntry("192.168.1.47", string.Empty, 3, since);
        var second = new ProxyClientEntry("192.168.1.49", string.Empty, 2, since);
        var snapshot = new StatusSnapshot("1.0", null, [])
        {
            ProxyEnabled = true,
            ProxyAnonymous = anonymous,
            ProxyCredentials = anonymous ? string.Empty : "example:password",
        };

        connections.Apply(snapshot with { ProxyClients = [first] });
        Assert.Equal(1, connections.ProxyClientCount);
        var row = Assert.Single(connections.ProxyClients);
        var connectionCount = Loc.Instance.Get("General_ProxyClientConnections", 3);
        Assert.Contains(connectionCount, row.Detail, StringComparison.Ordinal);

        connections.Apply(snapshot with { ProxyClients = [first, second] });
        Assert.Equal(2, connections.ProxyClientCount);

        var lastConnection = first with { Connections = 1 };
        connections.Apply(snapshot with { ProxyClients = [lastConnection, second] });
        Assert.Equal(2, connections.ProxyClientCount);

        connections.Apply(snapshot with { ProxyClients = [second] });
        Assert.Equal(1, connections.ProxyClientCount);

        connections.Apply(snapshot with { ProxyClients = [] });
        Assert.Equal(0, connections.ProxyClientCount);
        Assert.Empty(connections.ProxyClients);
    }

    [Fact]
    public void TheIpAccountEditor_SavesBothFieldsTogetherAndRejectsDuplicateAddresses()
    {
        var connection = new Silent();
        var connections = new ConnectionsViewModel(connection);
        var snapshot = new StatusSnapshot("1.0", null, []) { ProxyCredentials = "named:named-pass" };
        connections.Apply(snapshot);

        connections.AddProxyIpAccountCommand.Execute(null);
        var row = Assert.Single(connections.ProxyAccounts, account => account.IsIpAccount);
        row.User = "192.168.1.47";
        row.Password = "ip-pass";
        Assert.Empty(connection.Commands);
        Assert.True(row.CanSaveIpAccount);

        connections.SaveProxyIpAccountCommand.Execute(row);

        var command = Assert.Single(connection.Commands);
        Assert.Equal(SettingKeys.ProxyCredentials, command.Args[0]);
        Assert.Equal("named", Assert.Single(ProxyCredentials.Parse(command.Args[1])).User);
        var saved = Assert.Single(ProxyCredentials.ParseIpAccounts(command.Args[1])).Value;
        Assert.Equal("192.168.1.47", saved.Address.ToString());
        Assert.Equal("ip-pass", saved.Password);
        Assert.False(row.CanSaveIpAccount);

        connections.AddProxyIpAccountCommand.Execute(null);
        var duplicate = connections.ProxyAccounts.Last();
        duplicate.User = "192.168.1.47";
        connections.SaveProxyIpAccountCommand.Execute(duplicate);
        Assert.Single(connection.Commands);
        Assert.NotEmpty(duplicate.IpError);
    }

    // The rows of the tab after one snapshot with the proxy on.
    private static IReadOnlyList<ProxyEndpointRow> Rows(IReadOnlyList<string> addresses, IReadOnlyList<string>? places)
    {
        var connections = new ConnectionsViewModel(new Silent());
        connections.Apply(new StatusSnapshot("1.0", null, []) { ProxyEnabled = true, ProxyAddresses = addresses, ProxyPlaces = places });
        return [.. connections.ProxyEndpoints];
    }

    // Answers every command with nothing.
    private sealed class Silent : IAgentConnection
    {
        public event Action? Connected
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public List<IpcCommand> Commands { get; } = [];

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new IpcAck(true, string.Empty));
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose()
        {
        }
    }
}
