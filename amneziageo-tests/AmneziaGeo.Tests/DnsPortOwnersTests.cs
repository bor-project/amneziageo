using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class DnsPortOwnersTests
{
    [Fact]
    public void Udp4MatchesTheExactAddressAndWildcard()
    {
        var table = Convert.FromHexString("06000000"
            + "7F0000010035FFFF34120000"
            + "000000000035000078560000"
            + "7F0000020035000011000000"
            + "7F0000010036000022000000"
            + "7F0000010035000034120000"
            + "7F0000010035000000000000");

        var owners = DnsPortOwners.ReadRows(table, new IPEndPoint(IPAddress.Loopback, 53), ProtocolType.Udp);

        Assert.Equal(3, owners.Count);
        Assert.Contains((0x1234, new IPEndPoint(IPAddress.Loopback, 53)), owners);
        Assert.Contains((0x5678, new IPEndPoint(IPAddress.Any, 53)), owners);
        Assert.Contains((0, new IPEndPoint(IPAddress.Loopback, 53)), owners);
    }

    [Fact]
    public void Udp6ReadsAddressScopeAndPort()
    {
        var table = Convert.FromHexString("04000000"
            + "FE800000000000000000000000000001000000070035000034120000"
            + "00000000000000000000000000000000000000000035000078560000"
            + "FE800000000000000000000000000001000000080035000011000000"
            + "FE800000000000000000000000000001000000070036000022000000");
        var target = new IPEndPoint(IPAddress.Parse("fe80::1%7"), 53);

        var owners = DnsPortOwners.ReadRows(table, target, ProtocolType.Udp);

        Assert.Equal(2, owners.Count);
        Assert.Contains((0x1234, target), owners);
        Assert.Contains((0x5678, new IPEndPoint(IPAddress.IPv6Any, 53)), owners);
    }

    [Theory]
    [InlineData("127.0.0.1",
        "02000000"
        + "020000007F00000100350000000000000000000034120000"
        + "050000007F000001003500007F0000012710000078560000")]
    [InlineData("::1",
        "02000000"
        + "0000000000000000000000000000000100000000003500000000000000000000000000000000000000000000000000000200000034120000"
        + "0000000000000000000000000000000100000000003500000000000000000000000000000000000100000000271000000500000078560000")]
    public void TcpOnlyReportsListeners(string address, string hexTable)
    {
        var target = new IPEndPoint(IPAddress.Parse(address), 53);

        var owner = Assert.Single(DnsPortOwners.ReadRows(Convert.FromHexString(hexTable), target, ProtocolType.Tcp));

        Assert.Equal((0x1234, target), owner);
    }

    [Fact]
    public void IncompleteTableCannotAttributeAProcess()
    {
        var table = Convert.FromHexString("020000007F0000010035000034120000");

        Assert.Empty(DnsPortOwners.ReadRows(table, new IPEndPoint(IPAddress.Loopback, 53), ProtocolType.Udp));
    }
}
