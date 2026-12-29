using System.IO.Compression;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The archive handed to support: what it must never carry out of the machine, and what it must carry in.
/// A key or a password leaking here leaves the user's control the moment the file is sent.
/// </summary>
public sealed partial class DiagnosticsBundleTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"ageo-diag-{Guid.NewGuid():N}");
    private readonly string _dbPath;
    private readonly string _logPath;
    private SqliteStateStore _store = null!;
    private SqliteLogStore _logs = null!;

    /// <summary>
    /// ctor
    /// </summary>
    public DiagnosticsBundleTests()
    {
        _dbPath = Path.Combine(_root, "state.db");
        _logPath = Path.Combine(_root, "log.db");
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync();
        _logs = new SqliteLogStore(_logPath);
        await _logs.InitializeAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _logs.Dispose();
        _store.ClearPool();
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public void PrivateAndPresharedKeys_AreMasked()
    {
        var text = DiagnosticsBundle.Redact("PrivateKey = aBcD1234\nPresharedKey = zZzZ9999\nPublicKey = keepMe");

        Assert.DoesNotContain("aBcD1234", text, StringComparison.Ordinal);
        Assert.DoesNotContain("zZzZ9999", text, StringComparison.Ordinal);
        Assert.Contains("keepMe", text, StringComparison.Ordinal);
    }

    [Fact]
    public void CredentialsInsideAUrl_AreMasked()
    {
        var text = DiagnosticsBundle.Redact("wss://bob:hunter2@vpn.example.com/secretpath");

        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("secretpath", text, StringComparison.Ordinal);
        Assert.Contains("vpn.example.com", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task XrayRuntimeReportShowsProfileSettingsWithoutCredentials(bool applied, bool imported)
    {
        const string id = "cda26884-b9cd-4ce2-9188-34ebb59560ab";
        const string path = "profile-path-marker";
        const string name = "test-xray-report";
        var profile = imported
            ? $$"""
                {
                  "outbounds": [
                    {
                      "protocol": "vless",
                      "settings": { "address": "vpn.example", "port": 443, "id": "{{id}}" },
                      "streamSettings": { "network": "xhttp", "security": "reality",
                        "xhttpSettings": { "path": "/{{path}}" } }
                    }
                  ]
                }
                """
            : $"vless://{id}@vpn.example:443/?type=xhttp&security=reality&path={path}";
        await _store.SaveConfigAsync(name, profile).ConfigureAwait(false);
        var dns = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Client);
        var transport = new ConfigTransport(name, false) { MtuMode = MtuMode.Custom, Mtu = 1330, Ipv6Mode = Ipv6Mode.Off, XrayTun = dns };
        await _store.SetConfigTransportAsync(transport).ConfigureAwait(false);

        var settings = new SettingsStore(_store);
        var session = new LiveSession();
        using (var uapi = new UapiClient(NullLogger<UapiClient>.Instance))
        using (var firewall = new WindowsFirewall(NullLogger<WindowsFirewall>.Instance))
        {
            var inspector = new RuntimeInspector(settings, uapi, session, firewall, NullLogger<RuntimeInspector>.Instance);
            var report = await inspector.RenderAsync(_store, name, applied, CancellationToken.None).ConfigureAwait(false);

            Assert.Contains("Xray TUN", report, StringComparison.Ordinal);
            Assert.Contains("vpn.example:443", report, StringComparison.Ordinal);
            Assert.Contains("xhttp", report, StringComparison.Ordinal);
            Assert.Contains("reality", report, StringComparison.Ordinal);
            Assert.Matches(@"mtu\s+1330", report);
            Assert.Matches(@"ipv6\s+off", report);
            Assert.Matches(@"fake DNS\s+Client", report);
            Assert.Equal(applied, report.Contains("adapter status", StringComparison.Ordinal));
            Assert.DoesNotContain("unreachable", report, StringComparison.Ordinal);
            Assert.DoesNotContain(id, report, StringComparison.Ordinal);
            Assert.DoesNotContain(path, report, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task XrayArchiveAndCopyableLogKeepOnlyTheEndpoint()
    {
        const string uri = "vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@vpn.example:443/?type=xhttp&path=profile-path-marker";
        var message = $"connection rejected {uri}";
        var unixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var row = new LogRow(1, unixMs, "ERR", "Xray", message);
        var rendered = LogFormat.Render(row);
        Assert.Contains("connection rejected [REDACTED] (vpn.example:443)", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain("vless://", rendered, StringComparison.Ordinal);

        await _store.SaveConfigAsync("test-xray-archive", uri).ConfigureAwait(false);
        _logs.AppendAgent(unixMs, 5, "Xray", message);
        await _logs.FlushAsync().ConfigureAwait(false);
        var bundle = new DiagnosticsBundle(_store, _logs);
        var destination = Path.Combine(_root, "out");
        var archive = await bundle.WriteAsync(destination, "header\n", LogFormat.Render).ConfigureAwait(false);

        using (var zip = ZipFile.OpenRead(archive))
        using (var summaryReader = new StreamReader(zip.GetEntry("summary.txt")!.Open()))
        using (var logReader = new StreamReader(zip.GetEntry("ageo.log")!.Open()))
        {
            var summary = await summaryReader.ReadToEndAsync().ConfigureAwait(false);
            var log = await logReader.ReadToEndAsync().ConfigureAwait(false);
            Assert.Contains("Xray TUN", summary, StringComparison.Ordinal);
            Assert.DoesNotContain("plain UDP", summary, StringComparison.Ordinal);
            Assert.Contains("connection rejected [REDACTED] (vpn.example:443)", log, StringComparison.Ordinal);
            Assert.DoesNotContain("profile-path-marker", log, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheArchive_CarriesTheSummaryAndBothLogs()
    {
        await _store.SaveConfigAsync("srv", "[Interface]\nPrivateKey = topSecretKey\n");
        _logs.AppendAgent(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 5, "agent", "PrivateKey = anotherSecret");
        await _logs.FlushAsync();

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(
            Path.Combine(_root, "out"),
            "header\n",
            row => row.Message,
            new BundleSources(Runtime: _ => Task.FromResult("PrivateKey = topSecretKey"), Cache: _ => Task.FromResult("1.2.3.4 proxy")));

        using var zip = ZipFile.OpenRead(path);
        Assert.NotNull(zip.GetEntry("summary.txt"));
        Assert.NotNull(zip.GetEntry("config.txt"));
        Assert.NotNull(zip.GetEntry("cache.txt"));
        Assert.NotNull(zip.GetEntry("checks.log"));
        Assert.NotNull(zip.GetEntry("ageo.log"));
        Assert.NotNull(zip.GetEntry("routes.log"));

        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        var summary = await reader.ReadToEndAsync();
        Assert.Contains("profile-001:", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("srv", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheResolverLog_TravelsInTheArchive()
    {
        _logs.AppendDns(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 4, "DnsProxy", "the resolver in the tunnel stopped answering");
        await _logs.FlushAsync();

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("dns.log")!.Open());
        var text = await reader.ReadToEndAsync();

        Assert.Contains("the resolver in the tunnel stopped answering", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRunsOfTheChecks_TravelInTheArchive()
    {
        _logs.AppendCheck(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), "channel check for \"srv\"\n  verdict   nothing to blame");
        await _logs.FlushAsync();

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("checks.log")!.Open());
        var text = await reader.ReadToEndAsync();

        Assert.Contains("nothing to blame", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheConfigurationInTheArchive_CarriesNoKeys()
    {
        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(
            Path.Combine(_root, "out"),
            "header\n",
            row => row.Message,
            new BundleSources(Runtime: _ => Task.FromResult("PrivateKey = topSecretKey")));

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("config.txt")!.Open());
        var text = await reader.ReadToEndAsync();

        Assert.DoesNotContain("topSecretKey", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSummary_NamesTheFrontAndTheFeaturesTheServerOffers()
    {
        const string text = "[Interface]\nPrivateKey = topSecretKey\n\n[Peer]\nPublicKey = serverKey\nEndpoint = 10.0.0.1:51820\n";
        await _store.SaveConfigAsync("srv", text);
        await _store.SaveConfigAsync("plain", "[Interface]\nPrivateKey = another\n\n[Peer]\nPublicKey = serverKey\nEndpoint = 10.0.0.2:51820\n");
        await _store.SetConfigTransportAsync(new ConfigTransport("srv", true));
        await _store.SetConfigTransportAsync(new ConfigTransport("plain", true));
        const string bare = "[Interface]\nPrivateKey = third\n\n[Peer]\nPublicKey = serverKey\nEndpoint = 10.0.0.3:51820\n";
        await _store.SaveConfigAsync("bare", bare);
        await _store.SetConfigTransportAsync(new ConfigTransport("bare", true));
        await ServerOfferStore.WriteAsync(
            _store,
            "bare",
            ConfigServices.Target(bare)!,
            ServerOffer.Parse("""{"server":"amneziageo","version":"0.0.1.0","client":"c","features":{"routing":{"allowed":true}}}"""),
            DateTimeOffset.UtcNow);
        await ServerOfferStore.WriteAsync(
            _store,
            "srv",
            ConfigServices.Target(text)!,
            ServerOffer.Parse("""{"server":"amneziageo","version":"0.0.1.0","client":"c","features":{"websocket":{"port":8446},"routing":{"allowed":true},"hidden-feature-key":{}}}"""),
            DateTimeOffset.UtcNow);

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        var summary = await reader.ReadToEndAsync();

        Assert.Contains("websocket:  on -> 10.0.0.1:8446 (server)", summary, StringComparison.Ordinal);
        Assert.Contains("websocket:  on -> 10.0.0.2:51820 (settings)", summary, StringComparison.Ordinal);
        Assert.Contains("server:     ours 0.0.1.0, offers websocket, routing", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("hidden-feature-key", summary, StringComparison.Ordinal);
        Assert.Contains("websocket:  on, the server offers no front", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("topSecretKey", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheSummary_NamesTheHoldOfTheTraffic()
    {
        await _store.SaveConfigAsync("srv", "[Interface]\nPrivateKey = topSecretKey\n\n[Peer]\nPublicKey = serverKey\nEndpoint = 10.0.0.1:51820\n");
        await _store.SetConfigTransportAsync(new ConfigTransport("srv", true));

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("summary.txt")!.Open());
        var summary = await reader.ReadToEndAsync();

        Assert.Contains("inbound:    off", summary, StringComparison.Ordinal);
        Assert.Contains("hold:       on", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("leak guard", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeysInTheLogRows_AreMaskedInsideTheArchive()
    {
        _logs.AppendAgent(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 5, "agent", "PrivateKey = topSecretKey");
        await _logs.FlushAsync();

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        using var reader = new StreamReader(zip.GetEntry("ageo.log")!.Open());
        var text = await reader.ReadToEndAsync();

        Assert.DoesNotContain("topSecretKey", text, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRowsKeptInMemory_TravelInTheArchiveBesideAnEmptyJournal()
    {
        var recent = new RecentLog();
        recent.Add(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 3, "agent", "connected: srv");
        recent.Add(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 4, "agent", "PrivateKey = topSecretKey");

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(
            Path.Combine(_root, "out"),
            "header\n",
            row => $"[{row.Level}] {row.Source} {row.Message}",
            new BundleSources(Recent: _ => Task.FromResult(recent.Snapshot())));

        using var zip = ZipFile.OpenRead(path);
        Assert.Equal(string.Empty, await TextAsync(zip, "ageo.log"));
        var text = await TextAsync(zip, "recent.log");
        Assert.Contains("[INF] agent connected: srv", text, StringComparison.Ordinal);
        Assert.Contains("[WRN] agent PrivateKey = [REDACTED]", text, StringComparison.Ordinal);
        Assert.DoesNotContain("topSecretKey", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutRowsKeptInMemory_TheArchiveSaysSo()
    {
        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        Assert.Contains("not available on this system", await TextAsync(zip, "recent.log"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLibraryOfThePlatform_StandsInForTheStore()
    {
        const string text = "[Interface]\nPrivateKey = topSecretKey\n\n[Peer]\nPublicKey = serverKey\nEndpoint = 10.0.0.1:51820\n";
        await _store.SetConfigTransportAsync(new ConfigTransport("phone", true, 1380, MtuMode: MtuMode.Custom));

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(
            Path.Combine(_root, "out"),
            "header\n",
            row => row.Message,
            new BundleSources(Library: new BundleLibrary(["phone"], name => name == "phone" ? text : null, 7)));

        using var zip = ZipFile.OpenRead(path);
        var summary = await TextAsync(zip, "summary.txt");
        Assert.Contains("[configs] (1)", summary, StringComparison.Ordinal);
        Assert.Contains("  profile-001:", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("  phone:", summary, StringComparison.Ordinal);
        Assert.Contains("mtu:        1380", summary, StringComparison.Ordinal);
        Assert.Contains("websocket:  on -> 10.0.0.1:51820 (settings)", summary, StringComparison.Ordinal);
        Assert.Contains("[routing] list 7", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("topSecretKey", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRulesOfAList_ArePrintedUnderIt()
    {
        var rules = new[]
        {
            new GeoRule(GeoRuleKind.GeoSite, "youtube"),
            new GeoRule(GeoRuleKind.GeoIp, "ru", RouteRole.Direct),
            new GeoRule(GeoRuleKind.Domain, "ads.example", RouteRole.Block),
        };
        await _store.SaveRoutingListAsync(new RoutingList(0, "main", rules, [], [], [], [], [], [], [], []));

        var bundle = new DiagnosticsBundle(_store, _logs);
        var path = await bundle.WriteAsync(Path.Combine(_root, "out"), "header\n", row => row.Message);

        using var zip = ZipFile.OpenRead(path);
        var summary = await TextAsync(zip, "summary.txt");
        Assert.Contains("main: 3 rule(s)", summary, StringComparison.Ordinal);
        Assert.Contains("    proxy|geosite:youtube", summary, StringComparison.Ordinal);
        Assert.Contains("    direct|geoip:ru", summary, StringComparison.Ordinal);
        Assert.Contains("    block|domain:ads.example", summary, StringComparison.Ordinal);
    }

    private static async Task<string> TextAsync(ZipArchive zip, string entry)
    {
        using var reader = new StreamReader(zip.GetEntry(entry)!.Open());
        return await reader.ReadToEndAsync();
    }
}
