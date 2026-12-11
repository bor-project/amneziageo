using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class DialPathProbeTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    public async Task ProxyPortRecoveryClearsWarningWhileAnotherProxyIsDown(string host)
    {
        var address = IPAddress.Parse(host);
        using var offline = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        offline.Bind(new IPEndPoint(address, 0));
        using var recovering = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        recovering.Bind(new IPEndPoint(address, 0));

        var targets = new DialProbeTarget[]
        {
            new(host, ((IPEndPoint)offline.LocalEndPoint!).Port, true),
            new(host, ((IPEndPoint)recovering.LocalEndPoint!).Port, true),
        };

        Assert.Equal(DialPathIssue.Proxy, await DialPathProbe.CheckAsync(targets, null, TestContext.Current.CancellationToken).ConfigureAwait(true));
        recovering.Listen(8);
        Assert.Equal(DialPathIssue.None, await DialPathProbe.CheckAsync(targets, null, TestContext.Current.CancellationToken).ConfigureAwait(true));
    }

    [Fact]
    public async Task MissingPhysicalBindingDoesNotReportAnUnreachableServer()
    {
        var targets = new DialProbeTarget[] { new("127.0.0.1", null, false) };

        Assert.Equal(DialPathIssue.None, await DialPathProbe.CheckAsync(targets, _ => false, TestContext.Current.CancellationToken).ConfigureAwait(true));
    }
}
