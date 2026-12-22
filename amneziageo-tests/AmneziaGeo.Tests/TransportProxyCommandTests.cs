using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class TransportProxyCommandTests : IAsyncLifetime
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "ag-proxy-commands-" + Guid.NewGuid().ToString("N") + ".db");
    private SqliteStateStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task PublicCatalogOmitsCredentialsAndLocalGetReturnsTheRequestedDefinition()
    {
        var proxy = new OfferedProxy("draft", "Local", "websocket", "proxy.example.net", 443, "relay",
            new OfferedProxyTls("proxy.example.net", ""), new OfferedProxyAuth("bearer", "private-credential"), DateTimeOffset.MinValue);
        var saved = await Execute(IpcContract.OpSaveTransportProxy, "", JsonSerializer.Serialize(proxy, IpcJson.Options)).ConfigureAwait(false);
        Assert.True(saved.Ok);
        var listed = await Execute(IpcContract.OpListTransportProxies).ConfigureAwait(false);
        Assert.True(listed.Ok);
        Assert.DoesNotContain("private-credential", listed.Message);
        var local = await Execute(IpcContract.OpGetTransportProxy, saved.Message).ConfigureAwait(false);
        Assert.True(local.Ok);
        Assert.Contains("private-credential", local.Message);
        Assert.True((await Execute(IpcContract.OpRemoveTransportProxy, saved.Message).ConfigureAwait(false)).Ok);
        Assert.False((await Execute(IpcContract.OpGetTransportProxy, saved.Message).ConfigureAwait(false)).Ok);
    }

    [Fact]
    public async Task BadReferencesAndDefinitionsReturnErrorsWithoutChangingTheCatalog()
    {
        Assert.False((await Execute(IpcContract.OpGetTransportProxy, "null").ConfigureAwait(false)).Ok);
        Assert.False((await Execute(IpcContract.OpSaveTransportProxy, "", "{}").ConfigureAwait(false)).Ok);
        Assert.False((await Execute(IpcContract.OpSelectTransportProxy, "unknown", "null").ConfigureAwait(false)).Ok);
        Assert.Equal(0, (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision);
        Assert.Null(await TransportProxyCommands.TryExecuteAsync(_store, new IpcCommand("unrelated", [])).ConfigureAwait(false));
    }

    [Fact]
    public async Task ImportedProfileProbeChecksTheDestinationWithoutWritingAProfile()
    {
        var proxy = new OfferedProxy("draft", "Local", "websocket", "proxy.example.net", 443, "relay",
            new OfferedProxyTls("proxy.example.net", ""), new OfferedProxyAuth("bearer", "private-credential"), DateTimeOffset.MinValue,
            Targets: new(true, [new("vpn.example", 51820)]));
        var saved = await Execute(IpcContract.OpSaveTransportProxy, "", JsonSerializer.Serialize(proxy, IpcJson.Options)).ConfigureAwait(false);
        Assert.True(saved.Ok);
        var before = (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision;
        var key = Convert.ToBase64String(new byte[32]);
        var accepted = await TransportProxyCommands.TryExecuteAsync(_store,
            new IpcCommand(IpcContract.OpProbeTransportProxy, [saved.Message, "", "vpn.example", "51820", key]),
            probeTarget: (candidate, _) =>
            {
                Assert.Equal("vpn.example", candidate.TargetHost);
                Assert.Equal(51820, candidate.TargetPort);
                return Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available));
            }).ConfigureAwait(false);
        var denied = await Execute(IpcContract.OpProbeTransportProxy, saved.Message, "", "vpn.example", "51821", key).ConfigureAwait(false);

        Assert.True(accepted!.Ok);
        Assert.Equal("proxy-target-denied", denied.Message);
        Assert.Equal(before, (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision);
    }

    [Fact]
    public async Task ReorderingKeepsTheRunningFallbackUntilItIsUnchecked()
    {
        var key = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData("running-target"u8));
        var config = $"[Interface]\nPrivateKey = {key}\nAddress = 10.0.0.2/32\n[Peer]\nPublicKey = {key}\nEndpoint = vpn.example.net:51820\nAllowedIPs = 0.0.0.0/0";
        await _store.SaveConfigAsync("a", config).ConfigureAwait(false);
        var catalog = TransportProxyCatalog.For(_store);
        var proxy = new OfferedProxy("draft", "Relay", "websocket", "proxy.example.net", 443, "relay",
            new OfferedProxyTls("proxy.example.net", ""), new OfferedProxyAuth("bearer", "test-token"), DateTimeOffset.MinValue);
        var first = await catalog.SaveLocalAsync(null, proxy).ConfigureAwait(false);
        var second = await catalog.SaveLocalAsync(null, proxy).ConfigureAwait(false);
        var plan = new ProxyFailoverPlan(true, true, [first, second], [], [first, second]);
        await catalog.ConfigureFailoverAsync("a", plan).ConfigureAwait(false);
        var resolved = await catalog.ResolveCandidateAsync("a", second).ConfigureAwait(false);
        var actual = RunningTransportProxy.From(resolved, config);
        var changed = new List<string>();

        await SaveAsync(plan with { Order = [second, first] }).ConfigureAwait(false);
        Assert.Empty(changed);

        await SaveAsync(plan with { Disabled = [second] }).ConfigureAwait(false);
        Assert.Equal(["a"], changed);

        async Task SaveAsync(ProxyFailoverPlan updated)
        {
            var ack = await TransportProxyCommands.TryExecuteAsync(_store, new IpcCommand(IpcContract.OpProxyFailover,
                ["a", JsonSerializer.Serialize(updated, IpcJson.Options)]), running: ["a"], changed: changed.Add,
                actual: new Dictionary<string, RunningTransportProxy> { ["a"] = actual }).ConfigureAwait(false);
            Assert.True(ack!.Ok);
        }
    }

    [Fact]
    public async Task SelectionAndUsageCommandsKeepTheirOwnStateAndRestartOnlyWhenNeeded()
    {
        var key = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData("running-target"u8));
        var config = $"[Interface]\nPrivateKey = {key}\nAddress = 10.0.0.2/32\n[Peer]\nPublicKey = {key}\nEndpoint = vpn.example.net:51820\nAllowedIPs = 0.0.0.0/0";
        await _store.SaveConfigAsync("a", config).ConfigureAwait(false);
        var catalog = TransportProxyCatalog.For(_store);
        var proxy = new OfferedProxy("draft", "Relay", "websocket", "proxy.example.net", 443, "relay",
            new OfferedProxyTls("proxy.example.net", ""), new OfferedProxyAuth("bearer", "test-token"), DateTimeOffset.MinValue);
        var first = await catalog.SaveLocalAsync(null, proxy).ConfigureAwait(false);
        var second = await catalog.SaveLocalAsync(null, proxy).ConfigureAwait(false);
        var direct = RunningTransportProxy.From(null, config);
        var fallback = RunningTransportProxy.From(await catalog.ResolveCandidateAsync("a", second).ConfigureAwait(false), config);
        var changed = new List<string>();

        var plan = await SaveAsync(direct, "on").ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Empty(plan.Order);

        var staleEnabled = new ProxyFailoverPlan(true, true, [first, second], [], [first, second]);
        plan = await EditAsync(direct, staleEnabled).ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Equal([first, second], plan.Order);
        Assert.Empty(plan.Disabled);
        Assert.Empty(changed);
        Assert.Null(await catalog.FailoverAsync("a").ConfigureAwait(false));

        plan = await SaveAsync(direct, "on").ConfigureAwait(false);
        Assert.True(plan.Enabled);
        Assert.Equal([first, second], await catalog.FailoverAsync("a").ConfigureAwait(false));
        Assert.Equal(["a"], changed);

        changed.Clear();
        var staleDisabled = plan with { Enabled = false, Order = [second, first] };
        plan = await EditAsync(fallback, staleDisabled).ConfigureAwait(false);
        Assert.True(plan.Enabled);
        Assert.Equal([second, first], await catalog.FailoverAsync("a").ConfigureAwait(false));
        Assert.Empty(changed);

        plan = await SaveAsync(fallback, "off").ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Equal([second, first], plan.Order);
        Assert.Empty(plan.Disabled);
        Assert.Null(await catalog.ResolveAsync("a").ConfigureAwait(false));
        Assert.Equal(["a"], changed);

        plan = await SaveAsync(direct, "on").ConfigureAwait(false);
        Assert.True(plan.Enabled);
        plan = await EditAsync(fallback, plan with { Disabled = [first, second] }).ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Null(await catalog.FailoverAsync("a").ConfigureAwait(false));

        plan = await EditAsync(direct, plan with { Enabled = true, Disabled = [second] }).ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Equal(second, Assert.Single(plan.Disabled));
        Assert.Null(await catalog.ResolveAsync("a").ConfigureAwait(false));

        Task<ProxyFailoverPlan> EditAsync(RunningTransportProxy running, ProxyFailoverPlan updated) =>
            SaveAsync(running, JsonSerializer.Serialize(updated, IpcJson.Options), "selection");

        async Task<ProxyFailoverPlan> SaveAsync(RunningTransportProxy running, params string[] args)
        {
            var ack = await TransportProxyCommands.TryExecuteAsync(_store, new IpcCommand(IpcContract.OpProxyFailover, ["a", .. args]),
                running: ["a"], changed: changed.Add, actual: new Dictionary<string, RunningTransportProxy> { ["a"] = running }).ConfigureAwait(false);
            Assert.True(ack!.Ok, ack.Message);
            return Assert.IsType<ProxyFailoverPlan>(JsonSerializer.Deserialize<ProxyFailoverPlan>(ack.Message, IpcJson.Options));
        }
    }

    private async Task<IpcAck> Execute(string op, params string[] args) =>
        (await TransportProxyCommands.TryExecuteAsync(_store, new IpcCommand(op, args)).ConfigureAwait(false))!;
}
