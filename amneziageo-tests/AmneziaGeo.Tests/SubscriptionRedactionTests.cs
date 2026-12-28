using System.IO.Compression;
using System.Text.Json;
using AmneziaGeo.Cli;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task RejectedSubscriptionNeverEchoesItsToken()
    {
        const string invalid = "missing-scheme/subscription/hidden-feed-key";
        var ct = TestContext.Current.CancellationToken;
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library);

        var result = await service.AddAsync([invalid], ct).ConfigureAwait(false);

        Assert.False(result.Ack.Ok);
        var localized = IpcMessage.TryParse(result.Ack.Message, out var key, out _);
        Assert.True(localized);
        Assert.Equal("Agent_SubscriptionBadUrl", key);
        Assert.DoesNotContain("hidden-feed-key", result.Ack.Message, StringComparison.Ordinal);
        Assert.Empty(_library.Names);
    }
}

public sealed class SubscriptionRedactionTests
{
    private const string Secret = "hidden-feed-key";
    private const string Feed = "https://panel.example:8443/prefix/" + Secret + "?format=mixed";
    private const string Signed = "trojan://" + Secret + "@node.example:443?ag-hello=" + Secret;

    [Theory]
    [InlineData(Feed)]
    [InlineData(Signed)]
    [InlineData("profile amneziageo://import?url=" + Secret)]
    [InlineData("profile vpn://" + Secret)]
    [InlineData("profile vmess://" + Secret)]
    [InlineData("URL HTTPS://name:" + Secret + "@panel.example/stream")]
    [InlineData("""{"subscription":"https:\/\/panel.example\/hidden-feed-key"}""")]
    public void EmbeddedLinksAreNotDisclosed(string text)
    {
        var masked = CliSecrets.Mask(text);
        var redacted = DiagnosticsBundle.Redact(text);
        Assert.DoesNotContain(Secret, masked, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, redacted, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\uFEFF{\"outbounds\":[{\"password\":\"hidden-feed-key\"}]}")]
    [InlineData("{\"outbounds\":[{\"password\":\"hidden-feed-key\"}")]
    [InlineData("{\"outbounds\":[],\"outbounds\":[\"hidden-feed-key\"]}")]
    public void BrokenOrBomPrefixedDocumentDoesNotExposeAProfile(string text)
    {
        var masked = CliSecrets.Mask(text);
        Assert.DoesNotContain(Secret, masked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("X-Hwid")]
    [InlineData("X-AmneziaGeo-Installation")]
    [InlineData("x-amneziageo-device-name")]
    [InlineData(PersonalSubscriptionState.InstallationKey)]
    [InlineData(XrayOrigin.InstallationKey)]
    public void PersonalIdentityIsHiddenFromBroadcastsAndDiagnostics(string name)
    {
        var header = $"request {name}: {Secret}";
        var setting = $"stored {name}={Secret}";
        var document = new Dictionary<string, string>
        {
            [name] = Secret,
            ["line"] = header,
            ["X-AmneziaGeo-Version"] = "47",
        };
        var json = JsonSerializer.Serialize(document);

        foreach (var value in new[] { header, setting, json })
        {
            var masked = CliSecrets.Mask(value);
            var redacted = DiagnosticsBundle.Redact(value);
            Assert.DoesNotContain(Secret, masked, StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, redacted, StringComparison.Ordinal);
            if (value == json)
            {
                AssertVersion(masked);
                AssertVersion(redacted);
            }
        }

        static void AssertVersion(string value)
        {
            using var parsed = JsonDocument.Parse(value);
            var version = parsed.RootElement.GetProperty("X-AmneziaGeo-Version").GetString();
            Assert.Equal("47", version);
        }
    }

    [Theory]
    [InlineData("Authorization: Bearer " + Secret)]
    [InlineData("""{"X-AmneziaGeo-Installation":["hidden-feed-key"]}""")]
    [InlineData("https://panel.example/sub/personal/id?format=mixed#ag2.issuer.key." + Secret)]
    public void PersonalCredentialsAreNotDisclosed(string text)
    {
        var masked = CliSecrets.Mask(text);
        var redacted = DiagnosticsBundle.Redact(text);
        Assert.DoesNotContain(Secret, masked, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void BroadcastSubscriptionListKeepsCountsButNotTheFeedToken()
    {
        const string answer = """[{"name":"test","configs":7,"url":"https://panel.example/hidden-feed-key"}]""";
        var masked = CliSecrets.Mask(answer);
        using var document = JsonDocument.Parse(masked);
        var entry = document.RootElement[0];
        var count = entry.GetProperty("configs").GetInt32();
        var name = entry.GetProperty("name").GetString();
        Assert.Equal(7, count);
        Assert.Equal("test", name);
        Assert.DoesNotContain(Secret, masked, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ArchiveRedactsLinksAcrossConfigurationLogsAndSummary()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-diagnostic-urls-");
        var statePath = Path.Combine(folder.FullName, "state.db");
        var logsPath = Path.Combine(folder.FullName, "logs.db");
        var store = new SqliteStateStore(statePath);
        var logs = new SqliteLogStore(logsPath);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await logs.InitializeAsync().ConfigureAwait(false);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            logs.AppendAgent(timestamp, 5, "subscription", Feed);
            const string installation = "X-AmneziaGeo-Installation: " + Secret;
            logs.AppendAgent(timestamp, 5, "subscription", installation);
            await logs.FlushAsync().ConfigureAwait(false);
            var bundle = new DiagnosticsBundle(store, logs);
            var sources = new BundleSources(Runtime: _ => Task.FromResult(Signed));
            var path = await bundle.WriteAsync(folder.FullName, Feed, row => row.Message, sources, ct).ConfigureAwait(false);
            using var zip = ZipFile.OpenRead(path);
            var tested = 0;
            foreach (var entry in zip.Entries)
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream);
                var content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                Assert.DoesNotContain(Secret, content, StringComparison.Ordinal);
                if (entry.Name is "ageo.log" or "summary.txt" or "config.txt")
                {
                    Assert.Contains("[REDACTED]", content, StringComparison.Ordinal);
                    tested++;
                }
            }

            Assert.Equal(3, tested);
        }
        finally
        {
            logs.Dispose();
            logs.ClearPool();
            store.ClearPool();
            folder.Delete(recursive: true);
        }
    }
}
