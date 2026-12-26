using System.Globalization;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal static class GatewayDiagnostics
{
    internal const string IncidentKey = "gateway-incident-v1";
    private const int MaxLength = 16_384;
    private const string Unknown = "unavailable";

    private sealed record Incident(
        string Version,
        GatewayAlert Reason,
        GatewaySnapshot Gateway,
        int AgentPid,
        int TunnelPid,
        GatewayProcessSample[] Resources);

    internal static async Task RememberAsync(
        GatewaySnapshot snapshot,
        GatewayAlert reason,
        int agent,
        IStateStore store,
        ILogger logger,
        Task previous)
    {
        try
        {
            await previous.ConfigureAwait(false);
            var tunnel = Environment.ProcessId;
            var ids = agent > 0 ? new[] { agent, tunnel, snapshot.Pid } : [tunnel, snapshot.Pid];
            var samples = await ReadResourcesAsync(ids, logger, CancellationToken.None).ConfigureAwait(false);
            var version = DiagnosticsCollector.AppVersion();
            var processes = samples.ToArray();
            var incident = new Incident(version, reason, snapshot, agent, tunnel, processes);
            var data = JsonSerializer.Serialize(incident);
            if (data.Length <= MaxLength)
            {
                await store.SetSettingAsync(IncidentKey, data).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not save the gateway incident");
        }
    }

    internal static async Task<string> RenderAsync(
        IReadOnlyCollection<string> members,
        IStateStore store,
        ILogger logger,
        CancellationToken ct)
    {
        var requests = members.Select(name => SessionAsync(name, logger, ct));
        var sessions = await Task.WhenAll(requests).ConfigureAwait(false);
        var agent = Environment.ProcessId;
        var ids = new HashSet<int> { agent };
        foreach (var session in sessions)
        {
            if (session is { TunnelPid: > 0 })
            {
                ids.Add(session.TunnelPid);
            }

            if (session?.Gateway is { Pid: > 0 } gateway)
            {
                ids.Add(gateway.Pid);
            }

            if (session?.AppPid is > 0)
            {
                ids.Add(session.AppPid.Value);
            }
        }

        var text = new StringBuilder();
        text.AppendLine("CPU % of machine over interval_ms. UDP sockets include IPv4 and IPv6. Memory in bytes.");
        text.AppendLine("[live]");
        var pids = ids.ToArray();
        var processes = await ReadResourcesAsync(pids, logger, ct).ConfigureAwait(false);
        ProcessLine(text, "agent", agent, processes);
        if (sessions.Length == 0)
        {
            text.AppendLine("tunnel=not running gateway=not running");
        }

        foreach (var session in sessions)
        {
            ProcessLine(text, "tunnel", session?.TunnelPid, processes);
            if (session?.Gateway is { } gateway)
            {
                GatewayProcessLine(text, "gateway", gateway.Pid, session.TunnelPid, processes, gateway.ObservedUtc);
                Traffic(text, gateway);
            }
            else
            {
                text.AppendLine(session is null ? "gateway=unavailable" : "gateway=not reported");
            }

            if (session?.AppPid is { } pid)
            {
                GatewayProcessLine(text, "app-gateway", pid, session.TunnelPid, processes);
            }
        }

        text.AppendLine("[last recorded incident, historical]");
        await HistoryAsync(text, store, logger, ct).ConfigureAwait(false);
        return text.ToString();
    }

    private static async Task<IReadOnlyList<GatewayProcessSample>> ReadResourcesAsync(
        int[] pids,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            return await GatewayResources.CaptureAsync(pids, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Gateway resource counters unavailable");
            return [];
        }
    }

    private static async Task<GatewaySession?> SessionAsync(
        string name,
        ILogger logger,
        CancellationToken ct)
    {
        var session = await RuntimeSnapshotPipe.ReadGatewayAsync(name, logger, ct).ConfigureAwait(false);
        if (session is not null)
        {
            return session;
        }

        var service = TunnelPaths.ServiceName(name);
        var pid = (int)ProcessCatalog.PidOf(service);
        return pid > 0 ? new GatewaySession(pid, null, null) : null;
    }

    private static async Task HistoryAsync(
        StringBuilder text,
        IStateStore store,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            var data = await store.GetSettingAsync(IncidentKey, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(data))
            {
                text.AppendLine("none recorded");
                return;
            }

            var item = data.Length <= MaxLength ? JsonSerializer.Deserialize<Incident>(data) : null;
            if (item is not { Gateway: { Traffic: not null, Intervals.Length: <= GatewayTimeline.Capacity }, Resources.Length: <= 3,
                    Version.Length: > 0 and <= 160 }
                || item.Version.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '+' or '_')))
            {
                text.AppendLine(Unknown);
                return;
            }

            var gateway = item.Gateway;
            text.AppendLine($"app_version={item.Version} reason={item.Reason}");
            ProcessLine(text, "agent", item.AgentPid, item.Resources);
            ProcessLine(text, "tunnel", item.TunnelPid, item.Resources);
            GatewayProcessLine(text, "gateway", gateway.Pid, item.TunnelPid, item.Resources, gateway.ObservedUtc);
            Traffic(text, gateway);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "Gateway incident unavailable");
            text.AppendLine(Unknown);
        }
    }

    private static void GatewayProcessLine(
        StringBuilder text,
        string role,
        int pid,
        int tunnelPid,
        IReadOnlyList<GatewayProcessSample> resources,
        DateTimeOffset? observed = null)
    {
        if (pid == tunnelPid)
        {
            text.AppendLine($"{role}=in tunnel process pid={pid}");
            return;
        }

        ProcessLine(text, role, pid, resources, observed);
    }

    private static void ProcessLine(
        StringBuilder text,
        string role,
        int? pid,
        IReadOnlyList<GatewayProcessSample> resources,
        DateTimeOffset? observed = null)
    {
        if (pid is not > 0)
        {
            text.AppendLine($"role={role} pid=unavailable");
            return;
        }

        var process = resources.FirstOrDefault(p => p?.Pid == pid);
        if (process?.StartedUtc is null || process.StartedUtc > observed)
        {
            text.AppendLine($"role={role} pid={pid} metrics=unavailable");
            return;
        }

        var cpu = process.CpuPercent?.ToString("F2", CultureInfo.InvariantCulture) ?? Unknown;
        var memory = process.PrivateBytes?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        var udp = process.UdpSockets?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        text.AppendLine($"role={role} pid={pid} started={process.StartedUtc:O} sampled={process.SampledUtc:O} interval_ms={process.IntervalMs} cpu_pct={cpu} private_bytes={memory} udp_sockets={udp}");
    }

    private static void Traffic(StringBuilder text, GatewaySnapshot snapshot)
    {
        var t = snapshot.Traffic;
        var hop = snapshot.HopDrops?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        var growth = snapshot.GrowthDrops?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        text.AppendLine($"session={snapshot.Session:N} started={snapshot.StartedUtc:O} observed={snapshot.ObservedUtc:O}");
        text.AppendLine($"UDP flows created={t.Created} released={t.Released} current={t.Current} peak={t.Peak}");
        text.AppendLine($"outbound packets={t.SentPackets} bytes={t.SentBytes} repeated_to_peer={t.RepeatSends}");
        text.AppendLine($"replies packets={t.ReceivedPackets} bytes={t.ReceivedBytes}");
        text.AppendLine($"limits udp_growth_drops={growth} socket_limit_errors={t.SocketLimits}");
        text.AppendLine($"loop guard child_hop_drops={hop} relay_own_address={t.OwnAddress} live_socket_returns={t.Returns}");
        text.AppendLine($"drops malformed={t.Malformed} substituted={t.Substituted} unassigned={t.Unassigned} blocked={t.Blocked}");
        text.AppendLine($"failures open={t.OpenFailures} resolve={t.ResolveFailures} send={t.SendFailures} access_denied={t.AccessDenied} read={t.ReadFailures} reply={t.ReplyFailures} relay={t.RelayFailures}");
        text.AppendLine("UDP intervals (oldest first, gateway CPU % of one logical core, rates in packets/s)");
        foreach (var sample in snapshot.Intervals)
        {
            if (sample is not { Milliseconds: > 0 })
            {
                continue;
            }

            var scale = 1000d / sample.Milliseconds;
            var cpu = sample.CpuCorePercent?.ToString("F1", CultureInfo.InvariantCulture) ?? Unknown;
            var line = FormattableString.Invariant($"{sample.EndUtc:O} ms={sample.Milliseconds} core_pct={cpu} flows={sample.Flows} created={sample.Created} released={sample.Released} out/s={scale * sample.Sent:F2} replies/s={scale * sample.Received:F2} repeated/s={scale * sample.Repeated:F2}");
            text.AppendLine(line);
        }
    }
}
