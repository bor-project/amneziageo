using System.Net;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed class XrayProbeTests
{
    private const uint AlreadyExists = 5010;

    [Theory]
    [InlineData("127.0.0.1", 1, null, true, null)]
    [InlineData("::1", 1, null, true, null)]
    [InlineData("192.0.2.25", 4, null, true, "0.0.0.0")]
    [InlineData("2001:db8::8", 5, null, true, "::")]
    [InlineData("192.0.2.20", 5, "192.0.2.1", true, "192.0.2.1")]
    [InlineData("192.0.2.25", 0, null, false, null)]
    [InlineData("192.0.2.25", 1, "::1", false, null)]
    public void EndpointExclusionPreservesDirectRoutes(
        string destination,
        uint index,
        string? gateway,
        bool reachable,
        string? expected)
    {
        var address = IPAddress.Parse(destination);
        var hop = gateway is null ? null : IPAddress.Parse(gateway);
        var result = RouteManager.PlanEndpointRoute(address, index, hop);
        var actual = result.Gateway?.ToString();
        Assert.Equal(reachable, result.Reachable);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void HandoffOnlyRecognizesTheTwoTunnelChecks()
    {
        var primary = IPAddress.Parse("1.0.0.1");
        var fallback = IPAddress.Parse("9.9.9.9");
        var other = IPAddress.Parse("1.1.1.2");
        var primaryPort = XrayTunnelEngine.ProbePort(primary);
        var fallbackPort = XrayTunnelEngine.ProbePort(fallback);
        var otherPort = XrayTunnelEngine.ProbePort(other);
        Assert.Equal<ushort?>(443, primaryPort);
        Assert.Equal<ushort?>(443, fallbackPort);
        Assert.Null(otherPort);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProbeBorrowsResolverRouteAndOnlyRetriesOnFailure(bool firstOk)
    {
        var existing = IPAddress.Parse("1.0.0.1");
        var fallback = IPAddress.Parse("9.9.9.9");
        var table = new HashSet<IPAddress> { existing };
        var calls = new List<IPAddress>();
        var ct = TestContext.Current.CancellationToken;
        await XrayTunnelEngine.ConfirmRoutesAsync(Acquire, Check, ct).ConfigureAwait(false);
        var saved = Assert.Single(table);
        Assert.Equal(existing, saved);
        var expected = firstOk ? new[] { existing } : new[] { existing, fallback };
        Assert.Equal(expected, calls);

        (bool Available, Action? Release) Acquire(IPAddress address)
        {
            var result = table.Add(address) ? 0u : AlreadyExists;
            return RouteManager.ProbeRouteResult(result, () => table.Contains(address), () => table.Remove(address));
        }

        Task<bool> Check(XrayTlsProbe target)
        {
            var endpoint = target.Endpoint();
            var address = endpoint.Address;
            var expectedName = address.Equals(existing) ? "cloudflare-dns.com" : "dns.quad9.net";
            Assert.Equal(expectedName, target.ServerName);
            Assert.Contains(address, table);
            Assert.Equal(443, endpoint.Port);
            calls.Add(address);
            var success = firstOk || address.Equals(fallback);
            return Task.FromResult(success);
        }
    }

    [Fact]
    public void SplitRoutingIncludesBothTlsChecksOnlyFromProbeAddress()
    {
        const string input = """{"outbounds":[{"protocol":"vless","tag":"vpn"}]}""";
        var direct = new XrayRoutingBucket([], []);
        var probe = XrayTlsProbe.RouteFrom("198.19.0.4");
        var plan = new XrayRoutingInput(direct, direct, direct, false, false, probe);
        var config = XrayRoutingBuilder.Build(input, plan);
        using var doc = JsonDocument.Parse(config);
        var rule = doc.RootElement.GetProperty("routing").GetProperty("rules")[0];
        var addresses = rule.GetProperty("ip").EnumerateArray().Select(value => value.GetString()).ToArray();
        var source = rule.GetProperty("source")[0].GetString();
        var tag = rule.GetProperty("outboundTag").GetString();
        var port = rule.GetProperty("port").GetInt32();
        var network = rule.GetProperty("network").GetString();
        Assert.Equal(["1.0.0.1", "9.9.9.9"], addresses);
        Assert.Equal("198.19.0.4", source);
        Assert.Equal("vpn", tag);
        Assert.Equal(443, port);
        Assert.Equal("tcp", network);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FixedLoopbackChecksUseTheProfileTransport(bool imported)
    {
        const string direct = """
            {
              "outbounds": [
                {"tag":"ageo-tls-proxy","protocol":"freedom"},
                {"protocol":"vless","settings":{"vnext":[{"address":"example.org","port":443}]}},
                {"tag":"drop","protocol":"blackhole"}
              ],
              "routing":{"rules":[{"type":"field","network":"tcp","outboundTag":"ageo-tls-proxy"}]}
            }
            """;
        const string link = "vless://c0384224-17b9-4bf1-9af7-6bb89293a90d@example.org:443";
        var profile = XrayClientProfile.Read(imported ? direct : link);
        Assert.NotNull(profile);
        var hosts = new Dictionary<Uri, string> { [profile.Endpoint] = "192.0.2.1" };
        var options = XrayTunOptions.Default;
        var input = new XrayTunInput("probe-test", "Test", 1500, ["198.18.1.1/32"]);
        var plain = XrayConfigBuilder.BuildProfile(input, profile, hosts, options, null);
        using var unmodified = JsonDocument.Parse(plain);
        Assert.Equal(1, unmodified.RootElement.GetProperty("inbounds").GetArrayLength());

        var tunnel = input with { TlsProbePorts = [49871, 49872] };
        var text = XrayConfigBuilder.BuildProfile(tunnel, profile, hosts, options, null);
        using var verified = JsonDocument.Parse(text);
        var config = verified.RootElement;
        var inbounds = config.GetProperty("inbounds");
        var outbounds = config.GetProperty("outbounds");
        var rules = config.GetProperty("routing").GetProperty("rules");
        var routed = rules[0];
        var tags = routed.GetProperty("inboundTag");
        var outboundTag = routed.GetProperty("outboundTag").GetString();
        var primary = outbounds[imported ? 1 : 0];
        Assert.Equal(primary.GetProperty("tag").GetString(), outboundTag);
        Assert.Equal("vless", primary.GetProperty("protocol").GetString());
        if (imported)
        {
            Assert.Equal("ageo-tls-proxy-1", outboundTag);
            Assert.Equal("ageo-tls-proxy", rules[1].GetProperty("outboundTag").GetString());
        }

        Assert.Equal(3, inbounds.GetArrayLength());
        Assert.Equal(2, tags.GetArrayLength());
        for (var index = 0; index < tags.GetArrayLength(); index++)
        {
            var inbound = inbounds[index + 1];
            var settings = inbound.GetProperty("settings");
            Assert.Equal(tags[index].GetString(), inbound.GetProperty("tag").GetString());
            Assert.Equal("127.0.0.1", inbound.GetProperty("listen").GetString());
            Assert.Equal(49871 + index, inbound.GetProperty("port").GetInt32());
            Assert.Equal("tunnel", inbound.GetProperty("protocol").GetString());
            Assert.Equal("tcp", settings.GetProperty("network").GetString());
            Assert.Equal(443, settings.GetProperty("port").GetInt32());
            Assert.Equal(XrayTlsProbe.Targets[index].Address, settings.GetProperty("address").GetString());
        }
    }

    [Fact]
    public async Task FailedChecksReleaseEachTemporaryRouteBeforeTheNextAttempt()
    {
        var ct = TestContext.Current.CancellationToken;
        var active = false;
        var attempts = 0;
        var failure = await Assert.ThrowsAsync<ConnectFailureException>(
            () => XrayTunnelEngine.ConfirmRoutesAsync(Acquire, Check, ct)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.NoHandshake, failure.Reason);
        Assert.False(active);
        Assert.Equal(2, attempts);

        (bool Available, Action? Release) Acquire(IPAddress address)
        {
            Assert.False(active);
            active = true;
            return RouteManager.ProbeRouteResult(0u, () => false, () => active = false);
        }

        Task<bool> Check(XrayTlsProbe target)
        {
            Assert.True(active);
            attempts++;
            return Task.FromResult(false);
        }
    }

    [Fact]
    public async Task UnconfirmedRouteDoesNotPermitAProbe()
    {
        var ct = TestContext.Current.CancellationToken;
        var route = RouteManager.ProbeRouteResult(AlreadyExists, () => false, () => Assert.Fail("Unowned route"));
        Assert.False(route.Available);
        Assert.Null(route.Release);
        var failure = await Assert.ThrowsAsync<ConnectFailureException>(
            () => XrayTunnelEngine.ConfirmRoutesAsync(_ => route, _ => throw new InvalidOperationException(), ct)).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.TunnelSetupFailed, failure.Reason);
    }
}
#pragma warning restore xUnit1030
