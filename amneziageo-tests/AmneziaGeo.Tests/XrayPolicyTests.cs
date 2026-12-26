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
