using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class DnsFailureTests
{
    [Theory]
    [InlineData("dnsfilter", "dnsfilter")]
    [InlineData(null, null)]
    public void ConfirmedBindFailureCarriesOnlyItsObservedOwner(string? owner, string? expected)
    {
        var listener = new DnsListenerStatus(null, "::1", true, owner);

        Assert.Equal(new DnsFailure("port-in-use", expected), DnsFailure.From(listener, false));
    }

    [Theory]
    [InlineData(false, false, "proxy-no-response")]
    [InlineData(true, false, "system-resolver")]
    [InlineData(false, true, "system-resolver")]
    public void ResolverFailureDoesNotNameAnotherProgram(bool encrypted, bool localServed, string reason)
    {
        var listener = new DnsListenerStatus("127.0.0.2", "::1", false, "unused", encrypted);

        Assert.Equal(new DnsFailure(reason), DnsFailure.From(listener, localServed));
        Assert.Equal(new DnsFailure("system-resolver"), DnsFailure.From(null, localServed));
    }
}
