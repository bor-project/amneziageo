using System.Text.Json.Nodes;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class XrayDnsRoutingTests
{
    [Fact]
    public void DirectQueriesMatchOnlyListedNamesAndStopOnFailure()
    {
        var options = new XrayTunOptions(DirectDns: "192.0.2.1", RemoteDns: "192.0.2.2", UseProfileDns: true);
        var config = Build(options);
        var dns = config["dns"]!;
        var direct = dns["servers"]![0]!;
        var remote = dns["servers"]![1]!.GetValue<string>();
        var pattern = direct["domains"]![0]!.GetValue<string>();
        var address = direct["address"]!.GetValue<string>();
        var stop = direct["finalQuery"]!.GetValue<bool>();
        var skip = direct["skipFallback"]!.GetValue<bool>();
        var isolated = dns["disableFallbackIfMatch"]!.GetValue<bool>();
        var directTag = direct["tag"]!.GetValue<string>();
        var remoteTag = dns["tag"]!.GetValue<string>();
        var directRoute = Route(config, directTag);
        var remoteRoute = Route(config, remoteTag);

        Assert.Equal("domain:direct.example", pattern);
        Assert.Equal(options.DirectDns, address);
        Assert.Equal(options.RemoteDns, remote);
        Assert.True(stop);
        Assert.True(skip);
        Assert.True(isolated);
        Assert.Equal("ageo-direct", directRoute);
        Assert.Equal("vpn", remoteRoute);
    }

    [Fact]
    public void NamedDohUsesBootstrapForTheResolverAndTheSelectedExitForQueries()
    {
        var options = new XrayTunOptions(
            DirectDns: "https://local.example/dns-query",
            RemoteDns: "https://upstream.example/dns-query",
            BootstrapDns: "192.0.2.3",
            UseProfileDns: true);
        var config = Build(options);
        var dns = config["dns"]!;
        var bootstrap = dns["servers"]![0]!;
        var first = bootstrap["domains"]![0]!.GetValue<string>();
        var second = bootstrap["domains"]![1]!.GetValue<string>();
        var address = bootstrap["address"]!.GetValue<string>();
        var directTag = bootstrap["tag"]!.GetValue<string>();
        var remoteTag = dns["tag"]!.GetValue<string>();
        var direct = Socket(config, directTag);
        var remote = Socket(config, remoteTag);
        var strategy = remote["domainStrategy"]!.GetValue<string>();
        var dialer = remote["dialerProxy"]!.GetValue<string>();
        var localStrategy = direct["domainStrategy"]!.GetValue<string>();

        Assert.Equal(options.BootstrapDns, address);
        Assert.Equal("full:upstream.example", first);
        Assert.Equal("full:local.example", second);
        Assert.Equal("ForceIP", strategy);
        Assert.Equal("vpn", dialer);
        Assert.Equal("ForceIP", localStrategy);
        Assert.Null(direct["dialerProxy"]);
    }

    [Fact]
    public void WindowsLoopbackRelayRetainsItsOwnDnsPolicy()
    {
        var options = new XrayTunOptions(DirectDns: "192.0.2.1", RemoteDns: "192.0.2.2", UseProfileDns: true);
        var config = Build(options, tunAddress: null);
        var dns = config["dns"]!;
        var servers = dns["servers"]!.AsArray();
        var address = servers[0]!.GetValue<string>();
        var listen = config["inbounds"]![1]!["listen"]!.GetValue<string>();

        Assert.Single(servers);
        Assert.Equal(options.RemoteDns, address);
        Assert.Equal("127.0.0.1", listen);
        Assert.Null(dns["tag"]);
    }

    [Fact]
    public void CustomDnsServersTakePrecedenceOverStoredProfileResolvers()
    {
        var options = new XrayTunOptions(
            CustomJson: "{\"dns\":{\"servers\":[\"192.0.2.4\"]}}",
            UseJsonDns: true,
            DirectDns: "192.0.2.1",
            RemoteDns: "192.0.2.2",
            UseProfileDns: true);
        var config = Build(options);
        var dns = config["dns"]!;
        var servers = dns["servers"]!.AsArray();
        var address = servers[0]!.GetValue<string>();

        Assert.Single(servers);
        Assert.Equal("192.0.2.4", address);
        Assert.Null(dns["tag"]);
    }

    private static JsonObject Build(XrayTunOptions options, string? tunAddress = "198.19.0.2")
    {
        var input = new XrayTunInput("ageo-test", "Test", 1500, ["198.19.0.1/32"]);
        var main = new JsonObject { ["protocol"] = "vless", ["tag"] = "vpn" };
        var relay = new XrayDnsInput(53000, "192.0.2.5", TunAddress: tunAddress);
        var json = XrayConfigBuilder.Build(input, main, options, relay);
        var domain = new GeoDomain(GeoDomainKind.Domain, "direct.example");
        var direct = new XrayRoutingBucket([], [domain]);
        var empty = new XrayRoutingBucket([], []);
        var routing = new XrayRoutingInput(empty, direct, empty, true, false) { DnsOptions = options };
        var output = XrayRoutingBuilder.Build(json, routing);
        return JsonNode.Parse(output)!.AsObject();
    }

    private static string Route(JsonObject config, string source)
    {
        var rules = config["routing"]!["rules"]!.AsArray();
        var selected = rules.Single(rule => rule!["inboundTag"]![0]!.GetValue<string>() == source);
        return selected!["outboundTag"]!.GetValue<string>();
    }

    private static JsonObject Socket(JsonObject config, string source)
    {
        var destination = Route(config, source);
        var outbounds = config["outbounds"]!.AsArray();
        var selected = outbounds.Single(outbound => outbound!["tag"]!.GetValue<string>() == destination);
        return selected!["streamSettings"]!["sockopt"]!.AsObject();
    }
}
