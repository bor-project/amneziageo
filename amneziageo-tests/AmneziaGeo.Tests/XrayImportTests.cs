using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class XrayImportTests
{
    private const string Body = "dmxlc3M6Ly83MWI4MjhkMy0wOTI4LTQ3ZDctYWYwZi1lMDIzY2NiZGIwOTlAbG9jYWxob3N0OjM0NTY3P2VuY3J5cHRpb249bm9uZSZzZWN1cml0eT1ub25lJnR5cGU9dGNwI0FHMTAyMy1zYW1wbGUK";
    private const string Link = "vless://71b828d3-0928-47d7-af0f-e023ccbdb099@localhost:34567?encryption=none&security=none&type=tcp#AG1023-sample";

    [Fact]
    public void ImportsPanelSubscriptionAndLink()
    {
        var entries = SubscriptionCodec.Parse(Body);
        var item = Assert.Single(entries);
        Assert.Equal(Link, item.ConfText);
        Assert.Equal("AG1023-sample", item.Name);
        var file = ImportCodec.Recognize(Link);
        var qr = ImportCodec.RecognizeQr(Link);
        Assert.Equal(item, file.Config);
        Assert.Equal(item, qr.Config);
        ProfileImport.Validate(item.ConfText);
        var address = ProfileImport.Address(item.ConfText);
        Assert.Equal("localhost:34567", address);
    }

    [Theory]
    [InlineData("vless://invalid@host:443")]
    [InlineData("vless://71b828d3-0928-47d7-af0f-e023ccbdb099@host")]
    public void RejectsInvalidLink(string link)
    {
        var config = ImportCodec.Recognize(link);
        Assert.Equal(ImportKind.Unknown, config.Kind);
    }

    [Fact]
    public void SameEndpointWithTwoTransportsKeepsSeparateProfiles()
    {
        var second = Link.Replace("type=tcp", "type=ws", StringComparison.Ordinal);
        var entries = SubscriptionCodec.Parse($"{Link}\n{second}");
        var plan = SubscriptionMerge.Plan(entries, [], []);
        Assert.Equal(2, plan.Count);
        Assert.NotEqual(plan[0].Remark, plan[1].Remark);
    }

    [Fact]
    public void UniqueProfileKeepsItsNameAfterMoving()
    {
        var moved = Link.Replace("localhost:34567", "new.example:443", StringComparison.Ordinal);
        var entries = SubscriptionCodec.Parse(moved);
        var remark = SubscriptionMerge.KeyRemark(Link);
        var member = new SubscriptionMember("source", remark, "personal");
        var texts = new Dictionary<string, string> { ["personal"] = Link };
        var plan = SubscriptionMerge.Plan(entries, [member], ["personal"], texts);
        var change = Assert.Single(plan);
        Assert.Equal(SubscriptionChangeKind.Update, change.Kind);
        Assert.Equal("personal", change.ConfigName);
    }
}
