using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayNativeTests
{
    [WindowsFact("Windows gateway binaries")]
    public void GatewayDoesNotEmbedASecondCopyOfWintun()
    {
        var directory = AppContext.BaseDirectory;
        var gatewayPath = Path.Combine(directory, GatewayAdapter.Library);
        var wintunPath = Path.Combine(directory, "wintun.dll");
        var gateway = File.ReadAllBytes(gatewayPath);
        var wintun = File.ReadAllBytes(wintunPath);

        var image = gateway.AsSpan();
        var offset = image.IndexOf(wintun);
        Assert.Equal(-1, offset);
    }
}
