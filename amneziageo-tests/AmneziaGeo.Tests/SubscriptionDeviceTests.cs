using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData("occupied")]
    [InlineData("origin")]
    [InlineData("path")]
    [InlineData("pin")]
    [InlineData("format")]
    [InlineData("promotion")]
    public async Task ReusedSubscriptionNameDoesNotAuthorizeDeviceHeader(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var refresher = new SubscriptionRefresher(http, _store, _library);
        var held = await BindDeviceSourceAsync(ct).ConfigureAwait(false);
        var address = NativeXrayUrl.Replace("panel.example", "different.example", StringComparison.Ordinal);
        var path = NativeXrayUrl.Replace("feed/id", "feed/other", StringComparison.Ordinal);
        var pin = new string('a', 64);
        var requested = scenario switch
        {
            "pin" => held with { Pin = pin },
            "path" => held with { Url = path },
            "format" => held with { Url = NativeUrl },
            _ => held with { Url = address },
        };

        var outcome = scenario switch
        {
            "occupied" => await refresher.FirstReadAsync(requested, null, ct).ConfigureAwait(false),
            "promotion" => await refresher.AdoptAsync(held, address, ct).ConfigureAwait(false),
            _ => await refresher.CheckAsync(requested, ct).ConfigureAwait(false),
        };

        Assert.False(outcome.Ok);
        Assert.Equal(0, panel.Requests);
        var device = await _store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
        Assert.Null(device);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(held, saved);
    }

    [Fact]
    public async Task IndependentManualSubscriptionDoesNotInheritAnotherFeedsDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var refresher = new SubscriptionRefresher(http, _store, _library);
        await BindDeviceSourceAsync(ct).ConfigureAwait(false);
        await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
        var independent = new Subscription("independent", NativeUrl);
        var result = await refresher.FirstReadAsync(independent, null, ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.True(panel.Requests > 0);
        Assert.False(panel.SawDevice);
        Assert.False(panel.ChangedDevice);
    }

    private async Task<Subscription> BindDeviceSourceAsync(CancellationToken ct)
    {
        var origin = new Subscription("native", NativeXrayUrl, FromHello: true);
        var profile = new SubscriptionProfile(North, 0)
        {
            Issuer = "cf287ed1-eed2-49aa-b705-e0f6fadb144d",
            SourceId = new string('b', 64),
        };
        var member = new SubscriptionMember(origin.Name, North, "my-phone") { Profile = profile };
        await _store.SaveSubscriptionAsync(origin, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);
        await _library.AddAsync("my-phone", Vless, ct).ConfigureAwait(false);
        return origin;
    }
}
#pragma warning restore xUnit1030
