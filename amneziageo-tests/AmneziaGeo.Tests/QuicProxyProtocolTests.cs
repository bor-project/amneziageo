using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

public sealed class QuicProxyProtocolTests
{
    [Theory]
    [InlineData("01030000D9")]
    [InlineData("010800005F0A03323030")]
    [InlineData("010700005F0A821001")]
    public async Task ConnectAcceptsIndexedAndLiteralSuccessStatus(string response)
    {
        var bytes = Convert.FromHexString(response);
        using var stream = new MemoryStream(bytes);
        await QuicProxyProtocol.ReadConnectResponseAsync(stream, CancellationToken.None).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("01030000FF", "proxy-bad-answer")]
    [InlineData("01040000FF05", "proxy-auth")]
    [InlineData("010800005F0A03343031", "proxy-auth")]
    [InlineData("01030100D9", "proxy-bad-answer")]
    public async Task ConnectRejectsInvalidOrUnauthorizedResponses(string response, string expected)
    {
        var bytes = Convert.FromHexString(response);
        using var stream = new MemoryStream(bytes);
        var fault = await Assert.ThrowsAsync<TransportProxyFault>(() =>
            QuicProxyProtocol.ReadConnectResponseAsync(stream, CancellationToken.None)).ConfigureAwait(false);
        Assert.Equal(expected, fault.Code);
    }

    [Theory]
    [InlineData("041208013301AB60374201C0000000C671706A01", true)]
    [InlineData("040908013301AB60374201", true)]
    [InlineData("04070801AB60374201", false)]
    [InlineData("040B080133013301AB60374201", false)]
    public async Task RequiresWebTransportSettingsAndRejectsDuplicateEntries(string settings, bool accepted)
    {
        var bytes = Convert.FromHexString(settings);
        using var stream = new MemoryStream(bytes);
        var result = QuicProxyProtocol.ReadSettingsAsync(stream, CancellationToken.None);
        if (accepted)
        {
            await result.ConfigureAwait(false);
        }
        else
        {
            var fault = await Assert.ThrowsAsync<TransportProxyFault>(() => result).ConfigureAwait(false);
            Assert.Equal("proxy-bad-answer", fault.Code);
        }
    }
}
