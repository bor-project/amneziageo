using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Builds a redacted diagnostics bundle for support.
/// </summary>
internal sealed class DiagnosticsCollector
{
    private readonly SettingsStore _settings;
    private readonly SqliteLogStore _logs;
    private readonly RuntimeInspector _inspector;
    private readonly RecentLog _recent;
    private readonly SessionBook _sessions;
    private readonly ILogger<DiagnosticsCollector> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public DiagnosticsCollector(
        SettingsStore settings,
        SqliteLogStore logs,
        RuntimeInspector inspector,
        RecentLog recent,
        SessionBook sessions,
        ILogger<DiagnosticsCollector> logger)
    {
        _settings = settings;
        _logs = logs;
        _inspector = inspector;
        _recent = recent;
        _sessions = sessions;
        _logger = logger;
    }

    public async Task<string> CollectAsync(
        IStateStore store,
        TrayStatus tray,
        IReadOnlyDictionary<string, BundleSession> active,
        CancellationToken ct)
    {
        var target = tray.BoundTarget ?? tray.SelectedTarget ?? string.Empty;
        var running = active.ContainsKey(target);
        var held = running ? _inspector.HeldSessions(target) : null;
        var app = await _settings.LoadAsync(ct).ConfigureAwait(false);
        var header = Header(target, held, tray, app);
        var directory = TunnelPaths.DiagnosticsDirectory();
        var bundle = new DiagnosticsBundle(store, _logs);
        var notifications = app.ShowNotifications ? BundleNotifications.On : BundleNotifications.Off;
        var connections = new BundleConnections(
            tray.SelectedTarget, active, app.MultiServer, app.SurviveReboot,
            app.PeriodicReconnect, app.PeriodicReconnectIntervalSeconds, app.OtherVpn, notifications,
            MtuPlan.ResolveForLearnedLink, WgConfigEditor.GetDns);
        var members = active.Keys.ToArray();
        var sources = new BundleSources(
            (config, token) =>
            {
                var key = TunnelPaths.ConnectMessageKey(config);
                return store.GetSettingAsync(key, token);
            },
            token => RuntimeAsync(store, target, running, token),
            _ =>
            {
                var cache = held is null ? "no active tunnel" : RuntimeInspector.HeldText(held);
                return Task.FromResult(cache);
            },
            _ =>
            {
                var rows = Recent(target, running);
                return Task.FromResult(rows);
            },
            Gateway: token => GatewayDiagnostics.RenderAsync(members, store, _logger, token),
            Connections: connections);
        var zipPath = await bundle.WriteAsync(directory, header, LogFormat.Render, sources, ct).ConfigureAwait(false);

        _logger.LogInformation("the diagnostics archive is ready at {Path}; keys and addresses in it are masked, so it can be sent for support", zipPath);
        return zipPath;
    }

    // The configuration the tunnel runs on, or would run on at the next connect; keys are masked by the renderer.
    private async Task<string> RuntimeAsync(
        IStateStore store,
        string config,
        bool running,
        CancellationToken ct)
    {
        return config.Length == 0
            ? "no configuration is selected"
            : await _inspector.RenderAsync(store, config, running, ct, archive: true).ConfigureAwait(false);
    }

    // The rows this process keeps and the ones the process of the running tunnel keeps, by time.
    private IReadOnlyList<LogRow> Recent(string target, bool running)
    {
        var own = _recent.Snapshot();
        if (target.Length == 0 || !running || _inspector.HasLiveSession)
        {
            return own;
        }

        var report = RuntimeSnapshotPipe.Send(target, RuntimeSnapshotPipe.OpRecent, _logger);
        var rows = RecentLog.Parse(report);
        return RecentLog.Merge(own, rows);
    }

    private string Header(
        string target,
        SessionReport? held,
        TrayStatus tray,
        AppSettings s)
    {
        var sb = new StringBuilder();
        sb.AppendLine("AmneziaGeo diagnostics");
        sb.AppendLine($"app version:     {AppVersion()}");
        sb.AppendLine($"engine version:  {AppSettings.EngineVersion}");
        sb.AppendLine($"os:              {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"runtime:         {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine();
        sb.AppendLine("[settings]");
        sb.AppendLine($"log level:       {s.LogLevel}");
        sb.AppendLine($"routing log:     {(s.RouteLog ? "on" : "off")}");
        sb.AppendLine($"route ttl:       {s.RouteTtlSeconds}s");
        sb.AppendLine($"connect timeout: {s.ConnectTimeoutSeconds}s");
        sb.AppendLine($"dead threshold:  {s.DeadThresholdSeconds}s");
        sb.AppendLine($"geo auto-check:  {s.GeoAutoCheck} (interval {s.GeoCheckIntervalHours}h, validity {s.GeoCacheValidityHours}h)");
        sb.AppendLine($"all-udp:         {s.TunnelAllUdp}");
        sb.AppendLine();
        sb.AppendLine("[state]");
        sb.AppendLine($"selected target: {tray.SelectedTarget ?? "-"}");
        sb.AppendLine($"running:         {tray.Active}");
        sb.AppendLine($"connect failed:  {tray.ConnectFailed}");
        sb.AppendLine();
        foreach (var line in _sessions.Of(target).Lines(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), held))
        {
            sb.AppendLine(line);
        }

        sb.AppendLine();
        return sb.ToString();
    }

    internal static string AppVersion()
    {
        var assembly = typeof(DiagnosticsCollector).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return string.IsNullOrWhiteSpace(informational)
            ? assembly.GetName().Version?.ToString() ?? "?"
            : informational;
    }
}
