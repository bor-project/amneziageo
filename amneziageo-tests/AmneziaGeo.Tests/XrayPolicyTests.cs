using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

public sealed class XrayPolicyTests
{
    private const string Link = "vless://c6f287f1-7543-40b9-bcbf-ee906323ddc3@a.example:443?type=tcp#Office";
    private const string Answer = """
        {"server":"amneziageo","version":"1","client":"a","features":{
          "clientSettings":{
            "mtu":{"policy":"default","value":1320},
            "ipv6":{"policy":"default","value":"on"},
            "dns":{"policy":"required","value":"server"},
            "routing":{"policy":"required","value":true},
            "holdTraffic":{"policy":"default","value":false}
          },
          "dns":{"mode":"server","resolver":["10.0.0.1"]}
        }}
        """;

    [Fact]
    public async Task LocalChoicesSurviveRestartAndPolicyRemoval()
    {
        var folder = Directory.CreateTempSubdirectory("xray-settings-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await store.SaveConfigAsync("a", Link, ct).ConfigureAwait(false);
            var args = new[] { "a", "", "off", "False", "True", "", "own", "9.9.9.9" };
            var result = await ProfileChoiceCommands.SetAsync(store, args, ct).ConfigureAwait(false);
            Assert.True(result.Ok);
            store.ClearPool();
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(ct).ConfigureAwait(false);
            var local = await reopened.GetConfigTransportAsync("a", ct).ConfigureAwait(false);
            var dns = await reopened.GetConfigDnsAsync("a", ct).ConfigureAwait(false);
            var offer = ServerOffer.Parse(Answer);
            var settings = ClientProfileSettings.Resolve("a", Link, local, dns, offer);
            Assert.Equal(1320, settings.Transport!.Mtu);
            Assert.True(settings.Transport.HoldTraffic);
            Assert.True(settings.Transport.UseRouting);
            Assert.Equal(Ipv6Mode.Off, settings.Transport.Ipv6Mode);
            Assert.Equal(VpnDnsMode.Server, settings.Dns!.VpnMode);
            var expected = ProfileChoice.Dns | ProfileChoice.Routing;
            Assert.Equal(expected, settings.Locked);
            var restored = ClientProfileSettings.Resolve("a", Link, local, dns, ServerOffer.None);
            Assert.False(restored.Transport!.UseRouting);
            Assert.Equal(VpnDnsMode.Own, restored.Dns!.VpnMode);
            Assert.Equal("9.9.9.9", restored.Dns.VpnServers);
            var another = ClientProfileSettings.Resolve("b", Link, null, null, offer);
            Assert.False(another.Transport!.HoldTraffic);
            Assert.Equal(Ipv6Mode.On, another.Transport.Ipv6Mode);
            reopened.ClearPool();
        }
        finally
        {
            store.ClearPool();
            folder.Delete(true);
        }
    }

    [Fact]
    public async Task ProfileCommandsReadConfigurationOutsideSettingsStore()
    {
        var folder = Directory.CreateTempSubdirectory("xray-external-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var choices = new[] { "a", "1320", "off", "true", "true", "", "own", "1.1.1.1" };
            var result = await ProfileChoiceCommands.SetAsync(store, choices, ReadTextAsync, ct).ConfigureAwait(false);
            Assert.True(result.Ok);
            var options = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Client, Sniffing: XraySniffingMode.On);
            var settings = options.Write();
            var tun = new[] { "a", settings };
            var saved = await ProfileChoiceCommands.SetXrayTunAsync(store, tun, ReadTextAsync, ct).ConfigureAwait(false);
            Assert.True(saved.Ok);
            var transport = await store.GetConfigTransportAsync("a", ct).ConfigureAwait(false);
            var dns = await store.GetConfigDnsAsync("a", ct).ConfigureAwait(false);
            Assert.Equal(1320, transport!.Mtu);
            Assert.Equal(Ipv6Mode.Off, transport.Ipv6Mode);
            Assert.Equal(options, transport.XrayTun);
            Assert.Equal("1.1.1.1", dns!.VpnServers);
            var text = await store.GetConfigTextAsync("a", ct).ConfigureAwait(false);
            Assert.Null(text);
            var missing = new[] { "b", settings };
            var refused = await ProfileChoiceCommands.SetXrayTunAsync(store, missing, ReadTextAsync, ct).ConfigureAwait(false);
            Assert.False(refused.Ok);
        }
        finally
        {
            store.ClearPool();
            folder.Delete(true);
        }

        static Task<string?> ReadTextAsync(string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var text = name == "a" ? Link : null;
            return Task.FromResult(text);
        }
    }

    [Fact]
    public void OpenProfileTracksServerChangesWithoutSavingThem()
    {
        var connection = new NullAgentConnection();
        var vm = new ConfigTransportViewModel(connection, "a", false, 0, false);
        var entry = new ConfigEntry("a", "a.example:443", false, "idle", [], IsXray: true,
            UseRouting: false, VpnDnsMode: VpnDnsMode.Network, Ipv6Mode: Ipv6Mode.Auto);
        vm.ApplyProfile(entry);
        Assert.False(vm.ShowInbound);
        Assert.False(vm.RoutingSwitch);
        vm.HoldTraffic = false;
        var enforced = entry with
        {
            LockedSettings = ProfileChoice.Routing | ProfileChoice.Dns,
            VpnDnsMode = VpnDnsMode.Server,
            UseRouting = true
        };
        vm.ApplyProfile(enforced);
        Assert.False(vm.RoutingEditable);
        Assert.False(vm.DnsEditable);
        Assert.True(vm.RoutingSwitch);
        Assert.False(vm.HoldTraffic);
        Assert.True(vm.IsDirty);
        vm.Revert();
        vm.ApplyProfile(entry);
        Assert.True(vm.DnsEditable);
        Assert.True(vm.RoutingEditable);
        Assert.False(vm.RoutingSwitch);
        Assert.False(vm.IsDirty);
    }

    [Fact]
    public void RevisionFieldsDoNotRevealCredentials()
    {
        var updated = Link.Replace("a.example", "b.example", StringComparison.Ordinal);
        var fields = ConfigurationRevision.Fields(Link, updated);
        var field = Assert.Single(fields);
        Assert.Equal("Configuration", field);
    }
}
#pragma warning restore xUnit1030
