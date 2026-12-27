using System.Net;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Dispatches console subcommands to the application services.
/// </summary>
internal sealed class Cli(
    IStateStore store,
    ServiceManager serviceManager,
    ConfigRepository configRepo,
    SettingsStore settingsStore,
    GeoFileUpdater geoFileUpdater,
    GeoActivator geoActivator,
    RouteManager routes,
    UapiClient uapi,
    NetworkReconciler reconciler,
    TunnelRunner tunnelRunner,
    ConfigRunner configRunner,
    BackupService backupService,
    GeoConfigurator geoConfigurator,
    IGeoFileStore geoFiles,
    LogLevelWatcher logSettings,
    ILogger<Cli> logger)
{
    /// <summary>
    /// Runs the subcommand matching the given arguments.
    /// </summary>
    public async Task<int> RunAsync(string[] args)
    {
        switch (args)
        {
            case ["--service", var name, ..]:
                var (loaded, _) = await logSettings.ApplyAsync().ConfigureAwait(false);
                using (var levelCts = new CancellationTokenSource())
                {
                    var reconcile = logSettings.ReconcileTunnelAsync(loaded, levelCts.Token);
                    try
                    {
                        return await RunTunnelAsync(name).ConfigureAwait(false);
                    }
                    finally
                    {
                        levelCts.Cancel();
                        await reconcile.ConfigureAwait(false);
                    }
                }

            case ["install", var name, var configPath]:
                return await InstallTunnelAsync(name, configPath);
            case ["uninstall", var name]:
                return serviceManager.Uninstall(name);
            case ["start", var name]:
                return serviceManager.Start(name);
            case ["stop", var name]:
                return StopTunnel(name);
            case ["status", var name]:
                return serviceManager.Status(name);
            case ["agent-install", var target]:
                return serviceManager.InstallAgent(target);
            case ["agent-uninstall"]:
                return serviceManager.UninstallAgent();
            case ["agent-start"]:
                return serviceManager.StartAgent();
            case ["agent-stop"]:
                return serviceManager.StopAgent();
            case ["agent-status"]:
                return serviceManager.AgentStatus();
            case ["uapi-get", var name]:
                Console.WriteLine(uapi.Get(name));
                return 0;
            case ["tunnel-ip", var name, var ip]:
                return await DebugTunnelIpAsync(name, ip);
            case ["add-source", var kind, var url]:
                return await AddSourceAsync(kind, url);
            case ["list-sources"]:
                return await ListSourcesAsync();
            case ["update-sources"]:
                return await UpdateSourcesAsync();
            case ["remove-source", var name]:
                return await RemoveSourceAsync(name);
            case ["edit-source", var name, var kind, var url]:
                return await EditSourceAsync(name, kind, url);
            case ["geo-files"]:
                return await ListGeoFilesAsync();
            case ["geo-query", var kind, var key]:
                return await GeoQueryAsync(kind, key);
            case ["set-geo", var name, var toggle, .. var rules]:
                return await SetGeoAsync(name, toggle, rules);
            case ["settings"]:
                return await ShowSettingsAsync();
            case ["set-option", var key, var value]:
                return await SetOptionAsync(settingsStore, key, value).ConfigureAwait(false);
            case ["seed-domain", var name, var domain, var ip]:
                return await SeedDomainAsync(name, domain, ip);
            case ["domains", var name]:
                return await ListDomainsAsync(name);
            case ["config-add", var name, var path]:
                return await ConfigAddAsync(name, path);
            case ["config-list"]:
                return await ConfigListAsync();
            case ["config-show", var name]:
                return await ConfigShowAsync(name);
            case ["config-copy", var source, var destination]:
                return await ConfigCopyAsync(source, destination);
            case ["config-edit", var name, var path]:
                return await ConfigEditAsync(name, path);
            case ["config-remove", var name]:
                return await ConfigRemoveAsync(name);
            case ["routing-list-add", var listName, .. var listRules]:
                return await RoutingListAddAsync(listName, listRules);
            case ["assign-routing", var list]:
                return await AssignRoutingAsync(list);
            case ["set-websocket", var name, var toggle]:
                return await SetWebSocketAsync(name, toggle, null, null);
            case ["set-websocket", var name, var toggle, var port]:
                return await SetWebSocketAsync(name, toggle, port, null);
            case ["set-websocket", var name, var toggle, var port, var host]:
                return await SetWebSocketAsync(name, toggle, port, host);
            case ["connect"]:
                return await IpcCmdAsync(IpcContract.OpSetConnection, ["connect"]);
            case ["disconnect"]:
                return await IpcCmdAsync(IpcContract.OpSetConnection, ["disconnect"]);
            case ["config-run", var name]:
                return await ConfigRunAsync(name);
            case ["ipc-probe"]:
                return await IpcProbeAsync();
            case ["ipc-ui-probe", var seconds]:
                return await IpcUiProbeAsync(seconds);
            case ["ipc-cmd", var op, .. var cmdArgs]:
                return await IpcCmdAsync(op, cmdArgs);
            case ["tunnel-state"]:
                return await TunnelStateAsync(null);
            case ["tunnel-state", var name]:
                return await TunnelStateAsync(name);
            case ["backup", var path]:
                return await backupService.BackupAsync(path);
            case ["restore", var path]:
                return await backupService.RestoreAsync(path, false);
            case ["restore", var path, "--force"]:
                return await backupService.RestoreAsync(path, true);
            default:
                Console.WriteLine("AmneziaGeo Windows host");
                Console.WriteLine($"State DB: {TunnelPaths.StateDbFile()}");
                return 0;
        }
    }

    private async Task<int> AddSourceAsync(string kind, string url)
    {
        var sources = await store.ListGeoSourcesAsync();
        var position = sources.Count == 0 ? 1 : sources.Max(s => s.Position) + 1;
        var name = GeoSourceNames.Free(sources, kind.ToLowerInvariant(), position);
        await store.SaveGeoSourceAsync(new GeoSource(name, kind.ToLowerInvariant(), url, position));
        Console.WriteLine($"added source {name} ({kind}) {url}");
        return 0;
    }

    private async Task<int> ListSourcesAsync()
    {
        foreach (var source in await store.ListGeoSourcesAsync())
        {
            Console.WriteLine($"{source.Position}\t{source.Name}\t{source.Kind}\t{source.Url}");
        }

        return 0;
    }

    private async Task<int> UpdateSourcesAsync()
    {
        var sources = await store.ListGeoSourcesAsync();
        await Task.WhenAll(sources.Select(async source =>
        {
            try
            {
                var metadata = await geoFileUpdater.UpdateAsync(source);
                Console.WriteLine($"updated {metadata.Name}: {metadata.CategoryCount} entries, sha {metadata.Sha256[..12]}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"failed {source.Name}: {ex.Message}");
            }
        }));

        await RematerializeAllAsync();
        await geoConfigurator.RematerializeAllRoutingListsAsync();
        return 0;
    }

    private async Task<int> RemoveSourceAsync(string name)
    {
        await store.RemoveGeoSourceAsync(name);
        var path = TunnelPaths.GeoDataFile(name);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        Console.WriteLine($"removed source {name}");
        return 0;
    }

    private async Task<int> EditSourceAsync(string name, string kind, string url)
    {
        var existing = (await store.ListGeoSourcesAsync())
            .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (existing is null)
        {
            Console.WriteLine($"unknown source: {name}");
            return 1;
        }

        var normalizedKind = kind.Equals("geoip", StringComparison.OrdinalIgnoreCase) ? "geoip" : "geosite";
        await store.SaveGeoSourceAsync(existing with { Kind = normalizedKind, Url = url, Pin = existing.Url == url ? existing.Pin : string.Empty, ExpectedSha256 = existing.Url == url ? existing.ExpectedSha256 : string.Empty }).ConfigureAwait(false);
        if (!string.Equals(existing.Url, url, StringComparison.Ordinal))
        {
            var path = TunnelPaths.GeoDataFile(name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        Console.WriteLine($"edited source {name} ({normalizedKind}) {url}");
        return 0;
    }

    private async Task<int> ListGeoFilesAsync()
    {
        foreach (var metadata in await store.ListGeoFilesAsync())
        {
            Console.WriteLine($"{metadata.Name}\t{metadata.CategoryCount}\t{metadata.UpdatedAt:u}\t{metadata.SourceUrl}");
        }

        return 0;
    }

    private async Task<int> GeoQueryAsync(string kind, string key)
    {
        var index = GeoIndex.Load(await store.ListGeoSourcesAsync(), geoFiles);
        if (kind.Equals("ip", StringComparison.OrdinalIgnoreCase))
        {
            var cidrs = index.Cidrs(key);
            Console.WriteLine($"{key}: {cidrs.Count} cidrs");
            foreach (var cidr in cidrs.Take(5))
            {
                Console.WriteLine(cidr);
            }

            return 0;
        }

        var domains = index.Domains(key);
        Console.WriteLine($"{key}: {domains.Count} domains");
        foreach (var domain in domains.Take(5))
        {
            Console.WriteLine($"{domain.Kind} {domain.Value}");
        }

        return 0;
    }

    private async Task<int> SetGeoAsync(string name, string toggle, string[] ruleArgs)
    {
        var split = toggle.Equals("on", StringComparison.OrdinalIgnoreCase);
        var rules = new List<GeoRule>();
        foreach (var arg in ruleArgs)
        {
            var rule = ParseRule(arg);
            if (rule is not null)
            {
                rules.Add(rule);
            }
        }

        var index = GeoIndex.Load(await store.ListGeoSourcesAsync(), geoFiles);
        var (materializedRoutes, domains, apps) = GeoMaterializer.Materialize(rules, index);
        await store.SaveTunnelGeoAsync(new TunnelGeo(name, split, rules, materializedRoutes, domains, apps));
        Console.WriteLine($"set-geo {name}: split={split}, {rules.Count} rules -> {materializedRoutes.Count} routes, {domains.Count} domains, {apps.Count} apps");
        if (materializedRoutes.Count > 10000)
        {
            Console.WriteLine($"warning: {materializedRoutes.Count} routes is large (e.g. full-country geoip) and may strain the OS route table");
        }

        return 0;
    }

    private async Task<int> ShowSettingsAsync()
    {
        var settings = await settingsStore.LoadAsync();
        Console.WriteLine($"route-ttl-seconds\t{settings.RouteTtlSeconds}");
        Console.WriteLine($"connect-timeout-seconds\t{settings.ConnectTimeoutSeconds}");
        Console.WriteLine($"dead-threshold-seconds\t{settings.DeadThresholdSeconds}");
        return 0;
    }

    internal static async Task<int> SetOptionAsync(
        SettingsStore settingsStore,
        string key,
        string value,
        string? signalName = null)
    {
        if (!await settingsStore.SetAsync(key, value).ConfigureAwait(false))
        {
            Console.WriteLine($"invalid option or value; keys: {string.Join(", ", SettingsStore.Keys())}");
            return 1;
        }

        if (key == SettingKeys.MultiServer)
        {
            SettingChangeSignal.Notify(signalName ?? AgentMode.ChangeName);
        }
        else if (LocalProxyService.HandlesSetting(key))
        {
            SettingChangeSignal.Notify(signalName ?? LocalProxyService.ChangeName);
        }
        else if (WindowsHotspotService.HandlesSetting(key))
        {
            SettingChangeSignal.Notify(signalName ?? WindowsHotspotService.ChangeName);
        }
        else if (LogLevelWatcher.HandlesSetting(key))
        {
            SettingChangeSignal.Notify(signalName ?? LogLevelWatcher.ChangeName);
        }
        else if (SettingsStore.IsGeoScheduleSetting(key))
        {
            SettingChangeSignal.Notify(signalName ?? GeoUpdateCheckService.ChangeName);
        }

        Console.WriteLine($"set {key} = {value}");
        return 0;
    }

    private async Task<int> SeedDomainAsync(string name, string domain, string ip)
    {
        await store.SaveDomainResolutionAsync(name, new DomainResolution(domain.ToLowerInvariant(), [ip]), 0);
        Console.WriteLine($"seeded {name} {domain} -> {ip}");
        return 0;
    }

    private async Task<int> ListDomainsAsync(string name)
    {
        foreach (var resolution in await store.ListDomainResolutionsAsync(name))
        {
            Console.WriteLine($"{resolution.Domain} -> {string.Join(", ", resolution.Ips)}");
        }

        return 0;
    }

    private async Task<int> InstallTunnelAsync(string name, string configPath)
    {
        try
        {
            if (await configRepo.ExistsAsync(name))
            {
                await configRepo.EditAsync(name, configPath);
            }
            else
            {
                await configRepo.AddAsync(name, configPath);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            return 1;
        }

        return serviceManager.CreateService(name);
    }

    private async Task<int> ConfigAddAsync(string name, string path)
    {
        try
        {
            await configRepo.AddAsync(name, path);
            Console.WriteLine($"added config {name}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            return 1;
        }
    }

    private async Task<int> ConfigListAsync()
    {
        foreach (var name in await configRepo.ListAsync())
        {
            var endpoint = EndpointLabel(await configRepo.ReadTextAsync(name));
            Console.WriteLine($"{name}\t{endpoint}\t{serviceManager.QueryState(name)}");
        }

        return 0;
    }

    private async Task<int> ConfigShowAsync(string name)
    {
        if (!await configRepo.ExistsAsync(name))
        {
            Console.WriteLine($"unknown config: {name}");
            return 1;
        }

        var config = await configRepo.ReadTextAsync(name);
        Console.WriteLine($"config {name}");
        Console.WriteLine($"  endpoint: {EndpointLabel(config)}");
        Console.WriteLine($"  allowed:  {string.Join(", ", WgConfigEditor.GetAllowedIps(config))}");
        Console.WriteLine($"  service:  {serviceManager.QueryState(name)}");

        var geo = await store.GetTunnelGeoAsync(name);
        if (geo is not null)
        {
            Console.WriteLine($"  geo:      split={(geo.GeoSplit ? "on" : "off")}, {geo.Routes.Count} routes, {geo.Domains.Count} domains");
        }

        return 0;
    }

    private async Task<int> ConfigCopyAsync(string source, string destination)
    {
        try
        {
            await configRepo.CopyAsync(source, destination);
            Console.WriteLine($"copied config {source} -> {destination}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            return 1;
        }
    }

    private async Task<int> ConfigEditAsync(string name, string path)
    {
        try
        {
            await configRepo.EditAsync(name, path);
            Console.WriteLine($"updated config {name} (restart its tunnel to apply)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.Message);
            return 1;
        }
    }

    private async Task<int> ConfigRemoveAsync(string name)
    {
        await configRepo.RemoveAsync(name);
        Console.WriteLine($"removed config {name}");
        return 0;
    }

    private async Task<int> RunTunnelAsync(string name)
    {
        if (WindowsServiceHelpers.IsWindowsService())
        {
            var text = await store.GetConfigTextAsync(name).ConfigureAwait(false);
            if (XrayClientProfile.IsConfig(text))
            {
                var serviceName = TunnelPaths.ServiceName(name);
                using var service = new ManagedTunnelService(serviceName, ct => tunnelRunner.RunAsync(name, ct), logger);
                ServiceBase.Run(service);
                return service.ExitCode == 0 ? 0 : 1;
            }
        }

        await tunnelRunner.RunAsync(name).ConfigureAwait(false);
        return 0;
    }

    private async Task<int> ConfigRunAsync(string name)
    {
        if (!await configRepo.ExistsAsync(name))
        {
            Console.WriteLine($"unknown config: {name}");
            return 1;
        }

        using (var cts = new CancellationTokenSource())
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };
            await configRunner.RunAsync(name, cts.Token);
        }

        return 0;
    }

    private async Task<int> TunnelStateAsync(string? name)
    {
        if (name is null)
        {
            foreach (var state in await store.ListTunnelStatesAsync())
            {
                PrintState(state);
            }

            return 0;
        }

        var single = await store.GetTunnelStateAsync(name);
        if (single is null)
        {
            Console.WriteLine($"no live state for {name}");
            return 1;
        }

        PrintState(single);
        return 0;
    }

    private int StopTunnel(string name)
    {
        var code = serviceManager.Stop(name);
        reconciler.Reconcile(name);
        return code;
    }

    private static async Task<int> IpcProbeAsync()
    {
        var client = new StatusPipeClient();
        var received = new TaskCompletionSource<StatusSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connected += () => Console.WriteLine("[probe] connected to pipe");
        client.Disconnected += () => Console.WriteLine("[probe] disconnected from pipe");
        client.SnapshotReceived += snapshot => received.TrySetResult(snapshot);

        using (var cts = new CancellationTokenSource())
        {
            var loop = client.RunAsync(cts.Token);
            var first = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            cts.Cancel();
            await loop;

            if (first != received.Task)
            {
                Console.WriteLine("ipc-probe: no snapshot (is the agent running?)");
                return 1;
            }

            var snapshot = await received.Task;
            Console.WriteLine($"agent v{snapshot.AgentVersion} running={snapshot.Active} status={snapshot.BoundStatus} bound={snapshot.BoundTarget ?? "(none)"} selected={snapshot.SelectedTarget ?? "(none)"}");
            Console.WriteLine($"settings\trestart-required={snapshot.RestartRequired}");
            foreach (var config in snapshot.Configs)
            {
                Console.WriteLine($"config\t{config.Name}\t{config.Endpoint}\tgeo={(config.GeoSplit ? "on" : "off")}\t{config.Status}");
            }

            Console.WriteLine($"routing\t{snapshot.SelectedRoutingList?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}");

            foreach (var list in snapshot.RoutingLists ?? [])
            {
                Console.WriteLine($"routing-list\t{list.Id}\t{list.Name}\trules={list.RuleCount}\troutes={list.RouteCount}\tdomains={list.DomainCount}");
            }

            foreach (var source in snapshot.Sources ?? [])
            {
                Console.WriteLine($"source\t{source.Name}\t{source.Kind}\tupdated={source.Updated ?? "(never)"}\tcats={source.CategoryCount}");
            }

            return 0;
        }
    }

    private static async Task<int> IpcUiProbeAsync(string secondsArg)
    {
        if (!int.TryParse(secondsArg, System.Globalization.CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
        {
            Console.WriteLine("ipc-ui-probe requires positive seconds");
            return 1;
        }

        var client = new StatusPipeClient { AnnounceUi = true };
        client.Connected += () => Console.WriteLine("[ui-probe] connected (announced UI)");
        client.Disconnected += () => Console.WriteLine("[ui-probe] disconnected");
        client.SnapshotReceived += snapshot => Console.WriteLine($"[ui-probe] running={snapshot.Active} status={snapshot.BoundStatus}");

        using (var cts = new CancellationTokenSource())
        {
            var loop = client.RunAsync(cts.Token);
            await Task.Delay(TimeSpan.FromSeconds(seconds));
            Console.WriteLine("[ui-probe] closing connection");
            cts.Cancel();
            await loop;
        }

        return 0;
    }

    private static async Task<int> IpcCmdAsync(string op, string[] args)
    {
        var client = new StatusPipeClient();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Connected += () => connected.TrySetResult();

        using (var cts = new CancellationTokenSource())
        {
            var loop = client.RunAsync(cts.Token);
            var ready = await Task.WhenAny(connected.Task, Task.Delay(TimeSpan.FromSeconds(8)));
            if (ready != connected.Task)
            {
                cts.Cancel();
                await loop;
                Console.WriteLine("ipc-cmd: could not connect (is the agent running?)");
                return 1;
            }

            var ack = await client.SendCommandAsync(new IpcCommand(op, args), cts.Token);
            Console.WriteLine($"ack: ok={ack.Ok} {ack.Message}");
            cts.Cancel();
            await loop;
            return ack.Ok ? 0 : 1;
        }
    }

    private async Task<int> DebugTunnelIpAsync(string name, string ip)
    {
        var config = await configRepo.ReadTextAsync(name);
        var peer = WgConfigEditor.GetPeerPublicKey(config);
        var index = routes.FindTunnelIndex(name);
        if (peer is null || index is null)
        {
            Console.WriteLine($"missing peer key or adapter: peer={peer is not null}, adapter={index is not null}");
            return 1;
        }

        var success = geoActivator.TunnelIp(name, peer, index.Value, IPAddress.Parse(ip));
        Console.WriteLine($"tunnel-ip {ip} via {name} (if {index}): {success}");
        return success ? 0 : 1;
    }

    private async Task<int> RoutingListAddAsync(string name, IReadOnlyList<string> rules)
    {
        var existing = await store.GetRoutingListByNameAsync(name);
        var id = await geoConfigurator.ApplyToRoutingListAsync(existing?.Id ?? 0, name, rules);
        Console.WriteLine($"routing-list {name}: id={id}, {rules.Count} rule(s)");
        return 0;
    }

    private async Task<int> AssignRoutingAsync(string list)
    {
        long? listId = null;
        if (!list.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            var routingList = await store.GetRoutingListByNameAsync(list);
            if (routingList is null)
            {
                Console.WriteLine($"unknown routing list: {list}");
                return 1;
            }

            listId = routingList.Id;
        }

        await ConfigRouting.SelectCurrentListAsync(store, listId).ConfigureAwait(false);
        Console.WriteLine($"routing: {(listId is null ? "off" : list)}");
        return 0;
    }

    // Offline counterpart of the agent's set-websocket IPC op: writes transport straight to the store; an absent
    // port or host keeps the stored one.
    private async Task<int> SetWebSocketAsync(string name, string toggle, string? portText, string? hostText)
    {
        if (!await configRepo.ExistsAsync(name))
        {
            Console.WriteLine($"unknown config: {name}");
            return 1;
        }

        var current = await store.GetConfigTransportAsync(name);
        var port = portText is null ? current?.WebSocketPort ?? 0 : ConfigTransport.PortSent(portText);
        if (port < 0)
        {
            Console.WriteLine("invalid websocket port (1-65535)");
            return 1;
        }

        var host = hostText?.Trim() ?? current?.WebSocketHost ?? string.Empty;
        if (!WsEndpoint.Dials(host))
        {
            Console.WriteLine("invalid websocket host");
            return 1;
        }

        var on = toggle.Equals("on", StringComparison.OrdinalIgnoreCase);
        await store.SetConfigTransportAsync(new ConfigTransport(name, on, current?.Mtu ?? 1420, current?.UseIpv6 ?? false, current?.MtuMode ?? MtuMode.Auto, current?.UseRouter ?? true, current?.AllowInbound ?? false, current?.InboundNetwork ?? false, current?.UseRouting ?? true, host, port, current?.AllowSignal ?? true, current?.HoldTraffic ?? true) { ServicesPort = current?.ServicesPort ?? 0, Ipv6Mode = current is null ? Ipv6Mode.Auto : current.Ipv6Mode });
        Console.WriteLine($"set-websocket {name}: on={(on ? "on" : "off")}, port={port}, host={(host.Length == 0 ? "(default)" : host)}");
        return 0;
    }

    private async Task RematerializeAllAsync()
    {
        var index = GeoIndex.Load(await store.ListGeoSourcesAsync(), geoFiles);
        foreach (var name in await store.ListTunnelGeoNamesAsync())
        {
            var geo = await store.GetTunnelGeoAsync(name);
            if (geo is null)
            {
                continue;
            }

            var (materializedRoutes, domains, apps) = GeoMaterializer.Materialize(geo.Rules, index);
            await store.SaveTunnelGeoAsync(geo with { Routes = materializedRoutes, Domains = domains, Apps = apps });
        }
    }

    private static string EndpointLabel(string config)
    {
        foreach (var line in config.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Endpoint", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[(trimmed.IndexOf('=') + 1)..].Trim();
            }
        }

        return "(none)";
    }

    private static GeoRule? ParseRule(string text)
    {
        var colon = text.IndexOf(':');
        if (colon < 0)
        {
            return null;
        }

        var value = text[(colon + 1)..];
        var kind = text[..colon].ToLowerInvariant() switch
        {
            "geosite" => GeoRuleKind.GeoSite,
            "geoip" => GeoRuleKind.GeoIp,
            "domain" => GeoRuleKind.Domain,
            "cidr" => GeoRuleKind.Cidr,
            _ => (GeoRuleKind?)null,
        };
        return kind is null ? null : new GeoRule(kind.Value, value);
    }

    private static void PrintState(TunnelState state)
    {
        Console.WriteLine($"{state.Name}\t{state.Status}\t{state.UpdatedAt:u}");
    }
}
