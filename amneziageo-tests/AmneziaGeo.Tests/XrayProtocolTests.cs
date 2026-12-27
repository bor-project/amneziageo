using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Cli;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class XrayProtocolTests
{
    private const string Id = "24507e65-a011-488f-8ff1-f8a960534777";
    private const string Ticket = "ticket_value-01";
    private const string Download = """
        {"xmux":{"maxConcurrency":"16-32"},"downloadSettings":{"address":"down.example","port":8443,"network":"xhttp","security":"tls","xhttpSettings":{"path":"/down","mode":"stream-up"}}}
        """;

    [Theory]
    [InlineData("vless", "tcp", "")]
    [InlineData("vless", "tcp", "xtls-rprx-vision")]
    [InlineData("vless", "xhttp", "")]
    [InlineData("vmess", "tcp", "")]
    [InlineData("vmess", "xhttp", "")]
    [InlineData("trojan", "tcp", "")]
    [InlineData("trojan", "xhttp", "")]
    public void PanelProfileRoundTripsWithoutPuttingHelloInTheCore(
        string protocol,
        string network,
        string flow)
    {
        var original = Share(protocol, network, flow, false);
        var signed = Share(protocol, network, flow, true);
        var split = XrayLinkCodec.TrySplitHello(signed, out var unsigned, out var token);
        Assert.True(split);
        Assert.Equal(original, unsigned);
        Assert.Equal(Ticket, token);

        var qr = ImportCodec.RecognizeQr(signed);
        var link = ImportCodec.Recognize(signed);
        Assert.Equal(ImportKind.Config, qr.Kind);
        Assert.Equal(qr, link);
        Assert.Equal("Проверка", qr.Config?.Name);
        Assert.Equal(signed, qr.Config?.ConfText);
        var unavailable = XrayLinkCodec.IsImportBlocked(signed, false);
        var available = XrayLinkCodec.IsImportBlocked(signed, true);
        Assert.True(unavailable);
        Assert.False(available);
        var exported = VpnLinkCodec.Encode(signed, "local");
        Assert.Equal(signed, exported);
        ProfileImport.Validate(signed);
        var expected = protocol.ToUpperInvariant();
        var details = XrayDetails.Read(signed);
        Assert.Equal(expected, details?.Protocol);

        var profile = XrayClientProfile.Read(signed);
        Assert.NotNull(profile);
        Assert.DoesNotContain(Ticket, profile.Endpoint.OriginalString, StringComparison.Ordinal);
        var outbound = Runtime(profile);
        Assert.Equal(protocol, (string?)outbound["protocol"]);
        var settings = outbound["settings"]!;
        Assert.Equal("192.0.2.1", (string?)settings["address"]);
        Assert.Equal(443, (int?)settings["port"]);
        if (protocol == "trojan")
        {
            Assert.Equal("A+@/:Ж", (string?)settings["password"]);
            Assert.Null(settings["id"]);
        }
        else
        {
            Assert.Equal(Id, (string?)settings["id"]);
            if (protocol == "vmess")
            {
                Assert.Equal("aes-128-gcm", (string?)settings["security"]);
                Assert.Null(settings["encryption"]);
            }
            else
            {
                Assert.Equal("none", (string?)settings["encryption"]);
                var actualFlow = (string?)settings["flow"] ?? string.Empty;
                Assert.Equal(flow, actualFlow);
            }
        }

        var stream = outbound["streamSettings"]!;
        Assert.Equal(network, (string?)stream["network"]);
        Assert.Equal("reality", (string?)stream["security"]);
        var reality = stream["realitySettings"]!;
        Assert.Equal("front.example", (string?)reality["serverName"]);
        Assert.Equal("firefox", (string?)reality["fingerprint"]);
        Assert.Equal("public-test", (string?)reality["password"]);
        Assert.Equal("0abc", (string?)reality["shortId"]);
        Assert.Equal("/start", (string?)reality["spiderX"]);
        Assert.Equal("h2", (string?)reality["alpn"]![0]);
        Assert.Equal("http/1.1", (string?)reality["alpn"]![1]);
        if (network == "xhttp")
        {
            Assert.Equal(2, profile.Servers.Count);
            var transport = stream["xhttpSettings"]!;
            Assert.Equal("packet-up", (string?)transport["mode"]);
            Assert.Equal("origin.example", (string?)transport["host"]);
            Assert.Equal("/up/А?x=1", (string?)transport["path"]);
            AssertDownload(transport);
        }

        var replaced = XrayLinkCodec.TryReplaceAddress(signed, "2001:db8::1", 9443, out var moved);
        Assert.True(replaced);
        var updated = XrayClientProfile.Read(moved);
        Assert.NotNull(updated);
        Assert.Equal("2001:db8::1", updated.Endpoint.IdnHost);
        Assert.Equal(9443, updated.Endpoint.Port);
        Assert.Equal(profile.Endpoint.Query, updated.Endpoint.Query);
        Assert.Equal(profile.Endpoint.Fragment, updated.Endpoint.Fragment);
        Assert.Equal(profile.Endpoint.UserInfo, updated.Endpoint.UserInfo);
        var retained = XrayLinkCodec.TrySplitHello(moved, out _, out _);
        Assert.False(retained);

        var report = DiagnosticsBundle.Redact(signed);
        var broadcast = CliSecrets.Mask(signed);
        foreach (var redacted in new[] { report, broadcast })
        {
            Assert.DoesNotContain(Ticket, redacted, StringComparison.Ordinal);
            Assert.DoesNotContain(Id, redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("A%2B", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("eyJ", redacted, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("vless")]
    [InlineData("vmess")]
    [InlineData("trojan")]
    public void PortableBundleOnlyTransfersWorkingLinks(string protocol)
    {
        var original = Share(protocol, "xhttp", "", false);
        var signed = Share(protocol, "xhttp", "", true);
        var config = new PortableBundle.ConfigBlock("work", signed, null, null);
        var bundle = new PortableBundle.Bundle(PortableBundle.FormatTag, 3, [config], []);

        var foreignFile = JsonSerializer.Serialize(bundle);
        var accepted = PortableBundle.Deserialize(foreignFile);
        var imported = Assert.Single(accepted!.Configs);
        Assert.Equal(original, imported.ConfigText);

        var storedFile = PortableBundle.Serialize(bundle);
        var stored = JsonSerializer.Deserialize<PortableBundle.Bundle>(storedFile);
        var portable = Assert.Single(stored!.Configs);
        Assert.Equal(original, portable.ConfigText);
        Assert.Equal(signed, config.ConfigText);
    }

    [Fact]
    public void LegacyBundleKeepsItsRoutingLists()
    {
        const string wire = """
            {"format":"amneziageo-bundle","version":2,"configs":[],
             "lists":[{"name":"office","rules":["domain:example.org"]}]}
            """;
        var parsed = PortableBundle.Deserialize(wire);
        Assert.NotNull(parsed);
        var list = Assert.Single(parsed.RoutingLists);
        Assert.Equal("office", list.Name);
        var rule = Assert.Single(list.Rules);
        Assert.Equal("domain:example.org", rule);
    }

    [Fact]
    public void JsonUsesTheSameIndependentDownloadRoute()
    {
        var json = $$$"""
            {"outbounds":[{"protocol":"trojan","settings":{"servers":[{"address":"node.example","port":443,"password":"demo"}]},
             "streamSettings":{"network":"xhttp","xhttpSettings":{"extra":{{{Download}}} } } }]}
            """;
        var profile = XrayClientProfile.Read(json);
        Assert.NotNull(profile);
        Assert.Equal(2, profile.Servers.Count);
        var outbound = Runtime(profile);
        var transport = outbound["streamSettings"]!["xhttpSettings"]!;
        AssertDownload(transport);
        var exported = VpnLinkCodec.Encode(json, "renamed");
        Assert.Equal(json, exported);
        var qr = ImportCodec.RecognizeQr(json);
        Assert.Equal(json, qr.Config?.ConfText);
    }

    [Theory]
    [InlineData("ws")]
    [InlineData("websocket")]
    [InlineData("grpc")]
    [InlineData("httpupgrade")]
    [InlineData("kcp")]
    [InlineData("mkcp")]
    [InlineData("raw")]
    [InlineData("splithttp")]
    public void ThirdPartyLinksKeepTheirTransport(string network)
    {
        var link = $"vless://{Id}@vpn.example:443?security=tls&type={network}&sni=web.example&alpn=h2&serviceName=test&path=%2Fa";
        var profile = XrayClientProfile.Read(link);
        Assert.NotNull(profile);
        var outbound = Runtime(profile);
        Assert.Equal(network, (string?)outbound["streamSettings"]!["network"]);
        Assert.Equal("web.example", (string?)outbound["streamSettings"]!["tlsSettings"]!["serverName"]);
    }

    [Theory]
    [InlineData("trojan://%FF@host.example:443")]
    [InlineData("trojan://a%0Ab@host.example:443")]
    [InlineData("trojan://a%@host.example:443")]
    [InlineData("trojan://%20@host.example:443")]
    [InlineData("trojan://a%00@host.example:443")]
    [InlineData("vmess://invalid")]
    public void InvalidCredentialsDoNotCreateProfiles(string text)
    {
        var decoded = VpnLinkCodec.TryDecode(text);
        Assert.Null(decoded);
    }

    [Theory]
    [InlineData("ag-hello=bad&ag-hello=other")]
    [InlineData("ag-hello=bad&security=tls")]
    [InlineData("ag-hello=bad%2Fvalue")]
    [InlineData("%61g-hello=bad")]
    [InlineData("Ag-Hello=bad")]
    public void AmbiguousHelloNeverBecomesACredential(string query)
    {
        var text = $"trojan://pass@vpn.example:443?type=tcp&{query}#title";
        var valid = XrayLinkCodec.TrySplitHello(text, out var plain, out _);
        Assert.False(valid);
        Assert.DoesNotContain("bad", plain, StringComparison.Ordinal);
        Assert.EndsWith("#title", plain, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"downloadSettings":{}}""")]
    [InlineData("""{"downloadSettings":{"network":"xhttp","address":"host.example","port":0}}""")]
    [InlineData("""{"downloadSettings":{"network":"xhttp","address":"host.example","port":443,"security":"tls","tlsSettings":{"masterKeyLog":"local"}}}""")]
    [InlineData("""{"downloadSettings":{"network":"xhttp","address":"host.example","port":443,"xhttpSettings":{"downloadSettings":{}}}}""")]
    [InlineData("""{"ag-hello":"value"}""")]
    [InlineData("""{"keyFile":"local"}""")]
    public void ExtraCannotInjectExternalFilesOrInvalidDestinations(string extra)
    {
        var value = Uri.EscapeDataString(extra);
        var link = $"vless://{Id}@host.example:443?type=xhttp&extra={value}";
        var profile = XrayClientProfile.Read(link);
        Assert.Null(profile);
    }

    [Fact]
    public void TicketHwIdAndEmbeddedSerializationsAreRedacted()
    {
        const string text = """
            X-Hwid: hidden
            ag-hello=hidden
            {"ag-hello":"hidden","originLink":"hidden","signature":"hidden","ticket":{"payload":"hidden"}}
            """;
        var report = DiagnosticsBundle.Redact(text);
        Assert.DoesNotContain("hidden", report, StringComparison.Ordinal);
    }

    private static void AssertDownload(JsonNode transport)
    {
        var extra = transport["extra"]!;
        Assert.Equal("16-32", (string?)extra["xmux"]!["maxConcurrency"]);
        var download = extra["downloadSettings"]!;
        Assert.Equal("192.0.2.2", (string?)download["address"]);
        Assert.Equal(8443, (int?)download["port"]);
        Assert.Equal("down.example", (string?)download["tlsSettings"]!["serverName"]);
        Assert.Equal("/down", (string?)download["xhttpSettings"]!["path"]);
    }

    private static JsonNode Runtime(XrayClientProfile profile)
    {
        var endpoints = new Dictionary<Uri, string>();
        foreach (var server in profile.Servers)
        {
            endpoints[server] = server.Host == "down.example" ? "192.0.2.2" : "192.0.2.1";
        }

        var tun = new XrayTunInput("ageo-test", "Test", 1400, ["198.18.0.1/32"]);
        var json = XrayConfigBuilder.BuildProfile(tun, profile, endpoints, XrayTunOptions.Default, null);
        Assert.DoesNotContain(Ticket, json, StringComparison.Ordinal);
        Assert.DoesNotContain("ag-hello", json, StringComparison.Ordinal);
        var config = JsonNode.Parse(json);
        return config!["outbounds"]![0]!;
    }

    private static string Share(
        string protocol,
        string network,
        string flow,
        bool signed)
    {
        const string title = "Проверка";
        if (protocol == "vmess")
        {
            var fields = new Dictionary<string, object>
            {
                ["v"] = "2", ["ps"] = title, ["add"] = "vpn.example", ["port"] = 443, ["id"] = Id,
                ["aid"] = 0, ["scy"] = "aes-128-gcm", ["net"] = network, ["type"] = "none", ["tls"] = "reality",
                ["sni"] = "front.example", ["fp"] = "firefox", ["alpn"] = "h2,http/1.1",
                ["pbk"] = "public-test", ["sid"] = "0abc", ["spx"] = "/start",
            };
            if (network == "xhttp")
            {
                fields["mode"] = "packet-up";
                fields["path"] = "/up/А?x=1";
                fields["host"] = "origin.example";
                fields["extra"] = Download;
            }

            if (signed)
            {
                fields["ag-hello"] = Ticket;
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
            return "vmess://" + Convert.ToBase64String(bytes);
        }

        var credential = protocol == "trojan" ? "A%2B%40%2F%3A%D0%96" : Id;
        var link = $"{protocol}://{credential}@vpn.example:443?type={network}"
            + "&security=reality&sni=front%2eexample&fp=firefox&alpn=h2%2Chttp%2F1.1&pbk=public-test&sid=0abc&spx=%2Fstart";
        if (flow.Length != 0)
        {
            link += "&flow=" + flow;
        }

        if (network == "xhttp")
        {
            link += "&mode=packet-up&host=origin.example&path=%2Fup%2F%D0%90%3Fx%3D1&extra=" + Uri.EscapeDataString(Download);
        }

        if (signed)
        {
            link += "&ag-hello=" + Ticket;
        }

        return link + "#" + Uri.EscapeDataString(title);
    }
}
