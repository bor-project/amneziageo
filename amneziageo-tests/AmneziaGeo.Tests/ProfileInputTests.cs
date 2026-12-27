using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ProfileInputTests
{
    [Theory]
    [InlineData("vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443?security=none")]
    [InlineData("""{"outbounds":[{"protocol":"vless","settings":{"address":"node.example","port":443,"id":"89025c9d-283b-4b79-9c5f-954a9c16e802","encryption":"none"}}]}""")]
    public void AgentRecognizesXrayWithByteOrderMark(string text)
    {
        var input = "\uFEFF" + text;
        ProfileImport.Validate(input);
        var recognized = XrayClientProfile.IsConfig(input);
        var profile = XrayClientProfile.Read(input);
        Assert.True(recognized);
        Assert.NotNull(profile);
        Assert.Equal("node.example", profile.Endpoint.Host);
    }

    [Fact]
    public void WireGuardAcceptsByteOrderMark()
    {
        const string input = "\uFEFF[Interface]\nPrivateKey = QW1uZXppYUdlbyB0ZXN0IGludGVyZmFjZSBrZXkxISE=";
        ProfileImport.Validate(input);
    }

    [Theory]
    [InlineData("vless://sensitive-value@node.example:443?type=xhttp")]
    [InlineData("[Interface]\nPrivateKey = sensitive-value")]
    [InlineData("[Interface]\nvless://sensitive-value@node.example:443?type=xhttp")]
    [InlineData("[Interface]\nPrivateKey sensitive-value")]
    public void ValidationFailureDoesNotEchoTheInput(string input)
    {
        var error = Assert.Throws<WgConfigFormatException>(() => ProfileImport.Validate(input));
        var diagnostic = error.ToString();
        Assert.DoesNotContain("sensitive-value", diagnostic);
        Assert.DoesNotContain("sensitive-value", error.Offender);
        Assert.DoesNotContain("vless://", diagnostic);
    }
}
