using System.Text.Json;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class SubscriptionHelloSyncTests
{
    [Theory]
    [InlineData(true, """{"format":"personal-v2","state":"check","managed":[]}""")]
    [InlineData(true, """{"format":"mixed-v1","state":"changed","revision":"00000000000000000000000000000001","managed":["routes"]}""")]
    [InlineData(false, """{"format":"personal-v2","state":"check","managed":["routes"]}""")]
    [InlineData(false, """{"format":"personal-v2","state":"check","url":"https://other.example.test/","managed":[]}""")]
    [InlineData(false, """{"format":"mixed-v1","state":"current","revision":"stale","managed":[]}""")]
    public void ReadsOnlyRecognizedAndScopedSubscriptionStamps(bool accepted, string payload)
    {
        using var parsed = JsonDocument.Parse(payload);
        var features = new Dictionary<string, JsonElement> { [SubscriptionSyncOffer.Feature] = parsed.RootElement };
        var offer = new ServerOffer("1", "client", features);
        var stamp = offer.SubscriptionSync();
        Assert.Equal(accepted, stamp is not null);
    }
}
