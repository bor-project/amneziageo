using System.IO.Compression;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using SessionReport = AmneziaGeo.Ipc.SessionReport;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class DiagnosticsBundleTests
{
    private const string Office = "private-office";
    private const string Backup = "private-office+backup";
    private const string Secret = "diagnostic-control-secret";
    private const string SettingsText = "[Interface]\nPrivateKey = " + Secret
        + "\nAddress = 10.77.0.2/32\n[Peer]\nPublicKey = fixture\nEndpoint = vpn.example:51820\n";

    [Fact]
    public async Task SettingsFollowTheSelectedAndRunningProfilesAcrossExports()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SaveConfigAsync(Office, SettingsText, ct).ConfigureAwait(false);
        await _store.SaveConfigAsync(Backup, SettingsText, ct).ConfigureAwait(false);
        var first = new ConfigTransport(Office, false, UseRouting: false, HoldTraffic: false, AllowInbound: true);
        var second = new ConfigTransport(Backup, false, MtuMode: MtuMode.Custom, Mtu: 1380);
        await _store.SetConfigTransportAsync(first, ct).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(second, ct).ConfigureAwait(false);
        var dns = new ConfigDns(Office, Secret, VpnDnsMode.Network);
        await _store.SetConfigDnsAsync(dns, ct).ConfigureAwait(false);
        var list = new RoutingList(0, "test", [], [], [], [], [], [], [], [], []);
        var id = await _store.SaveRoutingListAsync(list, ct).ConfigureAwait(false);
        var policy = new RoutingSettings(id, "", true);
        await _store.SetRoutingSettingsAsync(policy, ct).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, Office, id, ct).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, Backup, null, ct).ConfigureAwait(false);

        var catalog = TransportProxyCatalog.For(_store);
        var tls = new OfferedProxyTls("cdn.example.com", "");
        var auth = new OfferedProxyAuth("vless", "ab8e048e-fc1c-4d43-8f5b-82d3d28ea9c3");
        var http = new OfferedXHttp("packet-up", "GET", "header");
        var proxy = new OfferedProxy("draft", "CDN", "xhttp", "cdn.example.com", 443, Secret,
            tls, auth, DateTimeOffset.MinValue, http);
        var reference = await catalog.SaveLocalAsync(null, proxy, ct).ConfigureAwait(false);
        await catalog.SelectAsync(Office, reference, ct, enabled: false).ConfigureAwait(false);
        await catalog.SelectAsync(Backup, null, ct).ConfigureAwait(false);

        var sessions = new Dictionary<string, BundleSession>();
        var status = new BundleConnections(
            Office, sessions, false, true, false, 37, false, BundleNotifications.Off,
            MtuPlan.ResolveForLearnedLink, WgConfigEditor.GetDns);
        var names = await _store.ListConfigNamesAsync(ct).ConfigureAwait(false);
        var initial = await ReadSettingsAsync(status, names, ct).ConfigureAwait(false);
        Assert.Contains("snapshot UTC:", initial);
        Assert.Contains("connection mode: single", initial);
        Assert.Contains("survive reboot:  on", initial);
        Assert.Contains("reconnect:       off", initial);
        Assert.Contains("retry interval:  37s", initial);
        Assert.Contains("other VPN:       off", initial);
        Assert.Contains("notifications:   off", initial);
        var office = Profile(initial, names, Office);
        Assert.Contains("selected:   on", office);
        Assert.Contains("connected:  off", office);
        Assert.Contains("proxy:      selected=on, enabled=off, active=off", office);
        Assert.Contains("list live:  off", office);
        Assert.Contains("routing:    off", office);
        Assert.Contains("mode=split, all-udp=on", office);
        Assert.Contains("vpn=network, resolved=network", office);
        Assert.Contains("mtu:        1440 (auto)", office);
        Assert.Contains("inbound:    server only", office);
        Assert.Contains("hold:       off", office);
        var backup = Profile(initial, names, Backup);
        Assert.Contains("proxy:      selected=off, enabled=off, active=off", backup);
        Assert.Contains("list saved: none", backup);
        Assert.Contains("mtu:        1380 (custom)", backup);

        await catalog.SetUsageAsync(Office, true, ct).ConfigureAwait(false);
        sessions[Office] = new BundleSession(true, true, SessionReport.ModeSplit);
        sessions[Backup] = new BundleSession(true, null, SessionReport.ModeFull);
        var next = status with
        {
            MultiServer = true, Selected = Backup, Notifications = BundleNotifications.On,
            OtherVpn = true, Reconnect = true, RetrySeconds = 12,
        };
        var updated = await ReadSettingsAsync(next, names, ct).ConfigureAwait(false);
        Assert.Contains("connection mode: multiple", updated);
        Assert.Contains("reconnect:       on", updated);
        Assert.Contains("retry interval:  12s", updated);
        Assert.Contains("other VPN:       on", updated);
        Assert.Contains("notifications:   on", updated);
        office = Profile(updated, names, Office);
        Assert.Contains("selected:   off", office);
        Assert.Contains("connected:  on", office);
        Assert.Contains("proxy:      selected=on, enabled=on, active=on", office);
        Assert.Contains("list live:  split", office);
        backup = Profile(updated, names, Backup);
        Assert.Contains("selected:   on", backup);
        Assert.Contains("connected:  on", backup);
        Assert.Contains("list live:  full", backup);
        Assert.Contains("active=unknown", backup);
    }

    [Fact]
    public async Task UnavailableProfileDoesNotHideAndroidAndXraySettings()
    {
        var ct = TestContext.Current.CancellationToken;
        const string xray = "vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@vpn.example:443/?type=xhttp&path=" + Secret;
        string? ReadProfile(string name) => name == Backup ? xray : throw new IOException(Secret);
        var names = new[] { Office, Backup };
        var source = new BundleLibrary(names, ReadProfile, null);
        var tun = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Client, RemoteDns: "https://dns.example/" + Secret);
        var transport = new ConfigTransport(Backup, false) { XrayTun = tun, Ipv6Mode = Ipv6Mode.Auto };
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var active = new Dictionary<string, BundleSession>();
        var status = new BundleConnections(
            Backup, active, false, null, true, 30, null, BundleNotifications.Brief,
            MtuPlan.ResolveForLearnedLink, WgConfigEditor.GetDns, RouterAvailable: true, InboundAvailable: false);
        var summary = await ReadSettingsAsync(status, names, ct, source).ConfigureAwait(false);
        var office = Profile(summary, names, Office);
        var backup = Profile(summary, names, Backup);
        Assert.Contains("survive reboot:  unsupported", summary);
        Assert.Contains("notifications:   brief", summary);
        Assert.Contains("settings:   unknown", office);
        Assert.Contains("transport:  Xray TUN", backup);
        Assert.Contains("proxy:      unsupported", backup);
        Assert.Contains("inbound:    unsupported", backup);
        Assert.Contains("fake DNS=Client", backup);
        Assert.Contains("ipv6:       auto -> on", backup);
    }

    [Fact]
    public async Task WindowsReportLeavesTheConfigurationOutOfTheArchive()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SaveConfigAsync(Office, SettingsText, ct).ConfigureAwait(false);
        var settings = new SettingsStore(_store);
        var session = new LiveSession();
        using var uapi = new UapiClient(NullLogger<UapiClient>.Instance);
        using var firewall = new WindowsFirewall(NullLogger<WindowsFirewall>.Instance);
        var inspector = new RuntimeInspector(settings, uapi, session, firewall, NullLogger<RuntimeInspector>.Instance);
        var report = await inspector.RenderAsync(_store, Office, false, ct, archive: true).ConfigureAwait(false);
        Assert.Contains("vpn.example:51820", report);
        Assert.DoesNotContain("[Interface]", report);
        Assert.DoesNotContain("PrivateKey", report);
        Assert.DoesNotContain("PublicKey", report);
        Assert.DoesNotContain(Secret, report);
    }

    private async Task<string> ReadSettingsAsync(
        BundleConnections status,
        IReadOnlyList<string> names,
        CancellationToken ct,
        BundleLibrary? library = null)
    {
        var bundle = new DiagnosticsBundle(_store, _logs);
        var directory = Path.Combine(_root, "out");
        var options = new BundleSources(
            Runtime: _ => Task.FromResult("config: " + Office),
            Cache: _ => Task.FromResult("config: " + Backup),
            Recent: _ => throw new IOException(Secret),
            Library: library, Connections: status);
        const string header = "log level: Error\nrouting log: off\n";
        var path = await bundle.WriteAsync(directory, header, LogFormat.Render, options, ct).ConfigureAwait(false);
        using var archive = ZipFile.OpenRead(path);
        foreach (var entry in archive.Entries)
        {
            var text = await TextAsync(archive, entry.FullName).ConfigureAwait(false);
            Assert.DoesNotContain(Secret, text);
            Assert.DoesNotContain("ab8e048e-fc1c-4d43-8f5b-82d3d28ea9c3", text);
            Assert.DoesNotContain("cda26884-b9cd-4ce2-9188-34ebb59560ab", text);
            Assert.DoesNotContain(Office, text);
            Assert.DoesNotContain("[Interface]", text);
            if (entry.FullName is "config.txt" or "cache.txt")
            {
                var name = entry.FullName == "config.txt" ? Office : Backup;
                var index = names.ToList().IndexOf(name) + 1;
                var label = $"config: profile-{index:D3}";
                Assert.Equal(label, text);
            }
        }

        return await TextAsync(archive, "summary.txt").ConfigureAwait(false);
    }

    private static string Profile(
        string summary,
        IReadOnlyList<string> names,
        string name)
    {
        var index = names.ToList().IndexOf(name) + 1;
        var marker = $"  profile-{index:D3}:";
        var start = summary.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var offset = start + marker.Length;
        var end = summary.IndexOf("  profile-", offset, StringComparison.Ordinal);
        return end < 0 ? summary[offset..] : summary[offset..end];
    }
}
#pragma warning restore xUnit1030
