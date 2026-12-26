using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.OS;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Session the tunnel raises when no head asks for it: the system starts an always-on tunnel with a bare intent,
/// and a tunnel the system killed comes back the same way.
/// </summary>
public sealed record VpnRequest(
    string Config,
    string Name,
    string? AppMode,
    string[]? AppList,
    int Mtu,
    bool Ipv6,
    string? WsHost,
    int WsPort,
    int EngineLog = 1,
    int MtuMode = 0,
    bool DirectTcp = true,
    bool ExcludeRoutes = false,
    string[]? BypassApps = null,
    bool LocalInTunnel = false,
    bool WsOffered = false,
    NoticeWords? Notice = null,
    int SignalPort = 0,
    string[]? SignalFrom = null,
    string[]? Bases = null,
    bool HoldTraffic = true,
    string[]? VpnDns = null,
    bool VpnDnsNetwork = false,
    ResolvedTransportProxy? TransportProxy = null,
    string SessionId = "",
    string TransportProxyFault = "",
    bool StartClaimed = false,
    IReadOnlyList<ResolvedTransportProxy>? ProxyCandidates = null,
    bool AllowSignalDisconnect = true,
    LinkedVpnPlan? Linked = null,
    ConfigDns? LinkedDns = null,
    Ipv6Mode LinkedIpv6 = Ipv6Mode.Auto);

/// <summary>
/// One probe the head hands to the tunnel: a socket is excused from the tunnel only inside the process that
/// owns it, so the run happens there and its payload comes back through a file.
/// </summary>
public sealed record ProbeRequest(string Target, string Path, string Taken, string UploadUrl, bool OwnUpload = false);

/// <summary>
/// Серверы карточек, которые тоннельный процесс меряет вместо головы: только он умеет увести сокет мимо туннеля.
/// </summary>
public sealed record CardsRequest(IReadOnlyList<SweepServer> Servers, bool CarriesDefault);

/// <summary>
/// The configuration the head wants the tunnel to move to while another one is connected. The tunnel asks its
/// server first: only the process of the tunnel dials past the tunnel.
/// </summary>
public sealed record SwitchRequest(string Config, string Name, string? WsHost, int WsPort, bool WsOffered, int EngineLog = 1,
    ResolvedTransportProxy? TransportProxy = null);

/// <summary>
/// Carries the routing rules and the tunnel stage between the head and the tunnel, which run in separate
/// processes: the head can then be unloaded whole while the tunnel keeps running.
/// </summary>
public static class VpnBridge
{
    /// <summary>
    /// Broadcast the tunnel sends on every stage change and every routing line.
    /// </summary>
    public const string ActionEvent = "org.amneziageo.android.VPN_EVENT";

    /// <summary>
    /// Broadcast that makes a running tunnel report its stage again.
    /// </summary>
    public const string ActionQuery = "org.amneziageo.android.VPN_QUERY";

    /// <summary>
    /// Broadcast that stops a running tunnel.
    /// </summary>
    public const string ActionStop = "org.amneziageo.android.VPN_STOP";

    /// <summary>
    /// Stage extra, a <see cref="VpnStage"/> value.
    /// </summary>
    public const string ExtraStage = "stage";

    /// <summary>
    /// Session name or failure reason extra.
    /// </summary>
    public const string ExtraDetail = "detail";

    /// <summary>
    /// Routing line extra.
    /// </summary>
    public const string ExtraTrace = "trace";
    public const string ExtraRoutingChanged = "routing-changed";

    /// <summary>
    /// Event line extra: one the head keeps whatever its capture floor is.
    /// </summary>
    public const string ExtraNote = "note";

    /// <summary>
    /// Source extra of an event line.
    /// </summary>
    public const string ExtraNoteSource = "notesource";

    /// <summary>
    /// Failure reason extra, a <see cref="AmneziaGeo.Ipc.ConnectFailureReason"/> name.
    /// </summary>
    public const string ExtraReason = "reason";

    /// <summary>
    /// Retry extra: failed attempts in a row of the connect being dialled.
    /// </summary>
    public const string ExtraRetry = "retry";

    public const string ExtraRetryPathIssue = "retry-path-issue";
    public const string ExtraRetryPathSession = "retry-path-session";

    /// <summary>
    /// Peer handshake extra: unix seconds of the server's last answer.
    /// </summary>
    public const string ExtraHandshake = "handshake";

    /// <summary>
    /// Receive rate extra: bits per second the peer carries in.
    /// </summary>
    public const string ExtraRxBits = "rxbits";

    /// <summary>
    /// Send rate extra: bits per second the peer carries out.
    /// </summary>
    public const string ExtraTxBits = "txbits";

    /// <summary>
    /// Handshake rate extra: sessions established per minute.
    /// </summary>
    public const string ExtraChurn = "churn";

    /// <summary>
    /// Rekey extra: seconds between the last two handshakes.
    /// </summary>
    public const string ExtraRekey = "rekey";

    /// <summary>
    /// Churning extra: whether the session keeps being re-established while nothing comes back through it.
    /// </summary>
    public const string ExtraChurning = "churning";

    /// <summary>
    /// Loss run extra: the longest run of the tunnel's own echoes lost one after another.
    /// </summary>
    public const string ExtraLossStreak = "lossrun";

    /// <summary>
    /// Loss extra: share of the tunnel's own echoes that never came back.
    /// </summary>
    public const string ExtraLoss = "loss";

    /// <summary>
    /// Round trip extra: milliseconds the tunnel's own echo took to the far end.
    /// </summary>
    public const string ExtraRtt = "rtt";

    /// <summary>
    /// Always-on extra: whether the system runs this tunnel as its always-on VPN.
    /// </summary>
    public const string ExtraAlwaysOn = "alwayson";

    /// <summary>
    /// Lockdown extra: whether always-on also blocks what would leave outside the tunnel.
    /// </summary>
    public const string ExtraLockdown = "lockdown";

    /// <summary>
    /// Broadcast that makes a running tunnel take the local proxy settings again.
    /// </summary>
    public const string ActionProxy = "org.amneziageo.android.VPN_PROXY";

    /// <summary>
    /// Broadcast that makes a running tunnel measure the destination the head left for it.
    /// </summary>
    public const string ActionProbe = "org.amneziageo.android.VPN_PROBE";

    /// <summary>
    /// Broadcast that makes a running tunnel measure the servers of the catalogue cards.
    /// </summary>
    public const string ActionCards = "org.amneziageo.android.VPN_CARDS";

    /// <summary>
    /// Broadcast that reapplies the idle window.
    /// </summary>
    public const string ActionRouteTtl = "org.amneziageo.android.VPN_ROUTE_TTL";

    /// <summary>
    /// Broadcast that makes a running tunnel ask the server of the configuration the head wants to move to.
    /// </summary>
    public const string ActionSwitch = "org.amneziageo.android.VPN_SWITCH";

    /// <summary>
    /// Broadcast that keeps the echoes of a running tunnel at the watched pace and makes it say what the link shows.
    /// </summary>
    public const string ActionWatch = "org.amneziageo.android.VPN_WATCH";

    internal const string ExtraLinkWatch = "linkWatch";
    internal const string ExtraLinkConfig = "linkConfig";

    /// <summary>
    /// Broadcast that hands a running tunnel the words of its notification.
    /// </summary>
    public const string ActionNotice = "org.amneziageo.android.VPN_NOTICE";

    /// <summary>
    /// Broadcast that refreshes a connecting carrier.
    /// </summary>
    public const string ActionTransportRefresh = "org.amneziageo.android.VPN_TRANSPORT_REFRESH";

    /// <summary>
    /// Renames the accepted session.
    /// </summary>
    public const string ActionSessionRename = "org.amneziageo.android.VPN_SESSION_RENAME";

    /// <summary>
    /// Shown loss extra: share of the tunnel's latest echoes lost since the link last came back.
    /// </summary>
    public const string ExtraNowLoss = "nowloss";

    /// <summary>
    /// Shown round trip extra: the best of the tunnel's latest echoes, in milliseconds.
    /// </summary>
    public const string ExtraNowRtt = "nowrtt";

    /// <summary>
    /// Shown loss run extra: the longest run of those echoes lost one after another.
    /// </summary>
    public const string ExtraNowRun = "nowrun";

    private const string PlanFile = "plan.json";
    private const string PlanStampFile = "plan-stamp.txt";
    private const string ProxyFile = "proxy.json";
    private const string ProxyStateFile = "proxy-state.json";
    private const string SessionsFile = "sessions.txt";
    private const string RequestFile = "session.json";
    private const string RunningTransportFile = "running-transport.json";
    private const string RestartRequiredFile = "restart-required.txt";
    private const string SessionRenameFile = "session-rename.json";
    private const string SessionRenameAckFile = "session-rename-ack.json";
    private const string RequestLockFile = "session.lock";
    private const int RequestLockWaitMs = 1000;
    private const string TransportRefreshFile = "transport-refresh.json";
    private const string ProbeFile = "probe.json";
    private const string RouteTtlFile = "route-ttl.txt";
    private const string ProbeResultFile = "probe-result.txt";
    private const string CardsFile = "cards.json";
    private const string CardsResultFile = "cards-result.txt";
    private const string SwitchFile = "switch.json";
    private const string SwitchResultFile = "switch-result.txt";
    private const string StageFile = "stage.txt";
    private const string RecentFile = "recent.txt";
    private const string MarksFile = "marks.txt";

    // Events of the tunnel kept at most.
    private const int RecentRows = 300;

    // The level the head stores an event of the tunnel at.
    private const string NoteLevel = "WRN";
    private const string ProcessSuffix = ":vpn";
    private static readonly object _stageGate = new();
    private static readonly object _recentGate = new();
    private static readonly object _requestGate = new();
    private static List<string>? _recent;

    /// <summary>
    /// Reports a stage to the head.
    /// </summary>
    public static void Publish(Context context, VpnStage stage, string? detail, string? reason = null,
        bool alwaysOn = false, bool lockdown = false, int retry = 0, DialPathIssue retryPathIssue = DialPathIssue.None,
        string? retryPathSession = null)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraStage, (int)stage);
        intent.PutExtra(ExtraAlwaysOn, alwaysOn);
        intent.PutExtra(ExtraLockdown, lockdown);
        intent.PutExtra(ExtraRetry, retry);
        if (retryPathIssue != DialPathIssue.None)
        {
            intent.PutExtra(ExtraRetryPathIssue, (int)retryPathIssue);
            intent.PutExtra(ExtraRetryPathSession, retryPathSession);
        }

        if (detail is not null)
        {
            intent.PutExtra(ExtraDetail, detail);
        }

        if (reason is not null)
        {
            intent.PutExtra(ExtraReason, reason);
        }

        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Reports the peer's last handshake and what the link carries to the head.
    /// </summary>
    public static void PublishLink(Context context, long unixSeconds, LinkReading reading)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraHandshake, unixSeconds);
        intent.PutExtra(ExtraRxBits, reading.RxBitsPerSecond);
        intent.PutExtra(ExtraTxBits, reading.TxBitsPerSecond);
        intent.PutExtra(ExtraChurn, reading.HandshakesPerMinute);
        intent.PutExtra(ExtraLoss, reading.LossPercent);
        intent.PutExtra(ExtraRtt, reading.RttMs);
        intent.PutExtra(ExtraChurning, reading.Churning);
        intent.PutExtra(ExtraLossStreak, reading.LossStreak);
        intent.PutExtra(ExtraRekey, reading.RekeySeconds);
        PutNow(intent, reading.Now);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Reports to the head what the link shows right now.
    /// </summary>
    public static void PublishLinkSample(Context context, LinkUpdate sample)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraLinkWatch, sample.Watch);
        intent.PutExtra(ExtraLinkConfig, sample.Config);
        PutNow(intent, sample.Now);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Reads the sample for a card subscription.
    /// </summary>
    public static LinkUpdate? ReadLinkSample(Intent intent)
    {
        var watch = intent.GetStringExtra(ExtraLinkWatch);
        var config = intent.GetStringExtra(ExtraLinkConfig);
        var reading = ReadNow(intent);
        return watch is not null && config is not null && reading is { } now
            ? new LinkUpdate(watch, config, now)
            : null;
    }

    /// <summary>
    /// Reads what the link shows out of an event of the tunnel; null where the event carries none.
    /// </summary>
    public static LinkNow? ReadNow(Intent intent)
    {
        return intent.HasExtra(ExtraNowLoss)
            ? new LinkNow(intent.GetIntExtra(ExtraNowLoss, LinkHealth.LossUnknown), intent.GetIntExtra(ExtraNowRtt, -1), intent.GetIntExtra(ExtraNowRun, 0))
            : null;
    }

    // Puts what the link shows into an event of the tunnel.
    private static void PutNow(Intent intent, LinkNow now)
    {
        intent.PutExtra(ExtraNowLoss, now.LossPercent);
        intent.PutExtra(ExtraNowRtt, now.RttMs);
        intent.PutExtra(ExtraNowRun, now.LossStreak);
    }

    /// <summary>
    /// Reports a routing line to the head.
    /// </summary>
    public static void PublishTrace(Context context, string line)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraTrace, line);
        context.SendBroadcast(intent);
    }

    public static void PublishRoutingChanged(Context context, string config)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraRoutingChanged, config);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Reports an event line to the head.
    /// </summary>
    public static void PublishNote(Context context, string source, string line)
    {
        var intent = Broadcast(context, ActionEvent);
        intent.PutExtra(ExtraNote, line);
        intent.PutExtra(ExtraNoteSource, source);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Writes the stage for a head that comes up while the tunnel runs.
    /// </summary>
    public static void WriteStage(VpnStage stage, string? detail)
    {
        try
        {
            lock (_stageGate)
            {
                var path = StagePath();
                var fresh = path + ".new";
                File.WriteAllText(fresh, $"{(int)stage}\n{detail}");
                File.Move(fresh, path, true);
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the tunnel stage failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the stage the tunnel wrote last; nothing when it wrote none.
    /// </summary>
    public static (VpnStage Stage, string Detail)? ReadStage()
    {
        try
        {
            var path = StagePath();
            if (!File.Exists(path))
            {
                return null;
            }

            var lines = File.ReadAllLines(path);
            if (lines.Length == 0
                || !int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var stage)
                || !Enum.IsDefined((VpnStage)stage))
            {
                return null;
            }

            return ((VpnStage)stage, lines.Length > 1 ? lines[1] : string.Empty);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the tunnel stage failed: " + ex);
            return null;
        }
    }

    /// <summary>
    /// Asks a running tunnel to report its stage; a tunnel that is not running answers nothing.
    /// </summary>
    public static void RequestState(Context context) => context.SendBroadcast(Broadcast(context, ActionQuery));

    /// <summary>
    /// Asks a running tunnel to stop; a service the head could start instead is barred from the background.
    /// </summary>
    public static void RequestStop(Context context) => context.SendBroadcast(Broadcast(context, ActionStop));

    /// <summary>
    /// Whether the tunnel process is alive; a tunnel the system has killed answers no query.
    /// </summary>
    public static bool IsRunning(Context context)
    {
        var manager = (ActivityManager?)context.GetSystemService(Context.ActivityService);
        foreach (var process in manager?.RunningAppProcesses ?? [])
        {
            if (process.ProcessName is { } name && name.EndsWith(ProcessSuffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Subscribes a receiver to one action inside the application; a handler names the thread it is called on.
    /// </summary>
    public static void Listen(Context context, BroadcastReceiver receiver, string action, Handler? handler = null)
    {
        var filter = new IntentFilter(action);
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu)
        {
            context.RegisterReceiver(receiver, filter, null, handler, ReceiverFlags.NotExported);
        }
        else
        {
            context.RegisterReceiver(receiver, filter, null, handler);
        }
    }

    /// <summary>
    /// Writes the rules the next session routes by; the lists are too large for a Binder transaction.
    /// </summary>
    public static bool WritePlan(GeoRoutingPlan plan)
    {
        try
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var stream = File.Create(PlanPath());
            JsonSerializer.Serialize(stream, plan);
            global::Android.Util.Log.Info("VpnBridge", $"routing plan written in {clock.ElapsedMilliseconds} ms, {stream.Length} bytes");
            return true;
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("VpnBridge", error, "writing the routing plan failed");
            return false;
        }
    }

    /// <summary>
    /// Whether the rules of a session stand on disk.
    /// </summary>
    public static bool PlanExists() => File.Exists(PlanPath());

    /// <summary>
    /// Returns the stamp of the rules on disk, empty when there is none.
    /// </summary>
    public static string ReadPlanStamp()
    {
        try
        {
            var path = PlanStampPath();
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the routing plan stamp failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Stamps the rules on disk; an empty stamp drops the mark and the next session builds them again.
    /// </summary>
    public static void WritePlanStamp(string stamp)
    {
        try
        {
            var path = PlanStampPath();
            if (stamp.Length == 0)
            {
                File.Delete(path);
                return;
            }

            File.WriteAllText(path, stamp);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the routing plan stamp failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the rules written for this session, the whole tunnel when there are none.
    /// </summary>
    public static GeoRoutingPlan ReadPlan()
    {
        try
        {
            var path = PlanPath();
            if (!File.Exists(path))
            {
                return GeoRoutingPlan.Full;
            }

            var clock = System.Diagnostics.Stopwatch.StartNew();
            using var stream = File.OpenRead(path);
            var plan = JsonSerializer.Deserialize<GeoRoutingPlan>(stream) ?? GeoRoutingPlan.Full;
            global::Android.Util.Log.Info("VpnBridge", $"routing plan read in {clock.ElapsedMilliseconds} ms, {stream.Length} bytes");
            return plan;
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("VpnBridge", error, "reading the routing plan failed");
            return GeoRoutingPlan.Full;
        }
    }

    /// <summary>
    /// Writes the session to raise again without a head.
    /// </summary>
    public static void WriteRequest(VpnRequest request) => WithRequest(() =>
    {
        WriteRequestLocked(request);
        return true;
    }, false, "writing");

    public enum StartOutcome
    {
        Ready,
        Missing,
        Superseded,
        Duplicate,
        InvalidProxy,
        Failed,
        Unavailable,
    }

    /// <summary>
    /// Stages the wanted session.
    /// </summary>
    public static (VpnRequest? Request, VpnRequest? Previous, bool Restored) TryStageRequest(VpnRequest carried) => WithRequest(() =>
    {
        var previous = ReadRequestLocked();
        var wanted = RefreshedRequest(carried with
        {
            SessionId = TransportProxyRefresh.NewSessionId(),
            StartClaimed = false,
        });
        try
        {
            WriteValidatedRequestLocked(wanted);
            return (wanted, previous, false);
        }
        catch (Exception ex)
        {
            LogRequestError("staging the wanted session failed", ex);
            var restored = false;
            try
            {
                restored = SameRequest(ReadRequestLocked(), previous)
                    || RestoreStagedRequestLocked(wanted.SessionId, previous);
            }
            catch (Exception rollbackError)
            {
                LogRequestError("restoring the staged session failed", rollbackError);
            }

            return (null, previous, restored);
        }
    }, (default(VpnRequest), default(VpnRequest), false), "staging");

    /// <summary>
    /// Restores an unconsumed staged session.
    /// </summary>
    public static bool TryRestoreStagedRequest(string sessionId, VpnRequest? previous) => WithRequest(() =>
    {
        try
        {
            return RestoreStagedRequestLocked(sessionId, previous);
        }
        catch (Exception ex)
        {
            LogRequestError("restoring the staged session failed", ex);
            return false;
        }
    }, false, "restoring the staged session");

    private static bool RestoreStagedRequestLocked(string sessionId, VpnRequest? previous)
    {
        var current = ReadRequestLocked();
        if (current?.SessionId != sessionId || current.StartClaimed
            || ReadRunningTransportState()?.SessionId == sessionId)
        {
            return false;
        }

        if (previous is null)
        {
            File.Delete(RequestPath());
            if (ReadRequestLocked() is not null || File.Exists(RequestPath()))
            {
                throw new IOException("The staged session was not removed.");
            }
        }
        else
        {
            WriteValidatedRequestLocked(previous);
        }

        return true;
    }

    private static bool SameRequest(VpnRequest? first, VpnRequest? second) =>
        JsonSerializer.Serialize(first) == JsonSerializer.Serialize(second);

    private static void WriteValidatedRequestLocked(VpnRequest request)
    {
        WriteAtomic(RequestPath(), request);
        if (!SameRequest(ReadRequestLocked(), request))
        {
            throw new IOException("The wanted session was not persisted.");
        }
    }

    private static void LogRequestError(string message, Exception error)
    {
        using var failure = global::Java.Lang.Throwable.FromException(error);
        global::Android.Util.Log.Warn("VpnBridge", failure, message);
    }

    /// <summary>
    /// Consumes the wanted session.
    /// </summary>
    public static (StartOutcome Outcome, VpnRequest? Request) TakeStartRequest(VpnRequest? carried, bool redelivery,
        string? sessionId = null, string? name = null, bool invalidProxy = false) => WithRequest(() =>
    {
        try
        {
            var stored = ReadRequestLocked();
            var tagged = !redelivery && !string.IsNullOrEmpty(sessionId ?? carried?.SessionId);
            var request = default(VpnRequest);
            if (tagged)
            {
                var expected = sessionId ?? carried!.SessionId;
                var expectedName = name ?? carried?.Name;
                if (stored is null || stored.SessionId != expected || stored.Name != expectedName)
                {
                    return (StartOutcome.Superseded, null);
                }

                if (stored.StartClaimed)
                {
                    return (StartOutcome.Duplicate, null);
                }

                request = stored;
            }
            else
            {
                if (invalidProxy && !redelivery)
                {
                    return (StartOutcome.InvalidProxy, null);
                }

                request = TransportProxyRefresh.RequestForStart(carried, stored, redelivery);
                if (request is null)
                {
                    return (StartOutcome.Missing, null);
                }

                if (!redelivery && carried is not null || string.IsNullOrEmpty(request.SessionId))
                {
                    request = request with { SessionId = TransportProxyRefresh.NewSessionId() };
                }
            }

            request = RefreshedRequest(request) with { StartClaimed = true };
            WriteValidatedRequestLocked(request);
            return invalidProxy && !redelivery
                ? (StartOutcome.InvalidProxy, null)
                : (StartOutcome.Ready, request);
        }
        catch (Exception ex)
        {
            LogRequestError("consuming the wanted session failed", ex);
            return (StartOutcome.Failed, null);
        }
    }, (StartOutcome.Unavailable, default(VpnRequest)), "starting");

    /// <summary>
    /// Selects the session delivered to the service.
    /// </summary>
    public static VpnRequest? StartRequest(VpnRequest? carried, bool redelivery) =>
        TakeStartRequest(carried, redelivery).Request;

    /// <summary>
    /// Prepares the running session for automatic recovery.
    /// </summary>
    public static VpnRequest? PrepareRequest() => WithRequest(() =>
    {
        var request = ReadRequestLocked();
        if (request is null)
        {
            return null;
        }

        var refreshed = RefreshedRequest(request);
        if (refreshed != request)
        {
            WriteRequestLocked(refreshed);
        }

        return refreshed;
    }, default(VpnRequest), "preparing");

    /// <summary>
    /// Updates the durable session inside the service.
    /// </summary>
    public static void UpdateRequest(Func<VpnRequest, VpnRequest> change) => WithRequest(() =>
    {
        if (ReadRequestLocked() is { } request)
        {
            WriteRequestLocked(change(request));
        }

        return true;
    }, false, "updating");

    private static T WithRequest<T>(Func<T> action, T failure, string operation)
    {
        try
        {
            var started = Stopwatch.GetTimestamp();
            if (!Monitor.TryEnter(_requestGate, RequestLockWaitMs))
            {
                throw new TimeoutException("The session request gate timed out.");
            }

            try
            {
                using var lease = RequestLease.Acquire(RequestLockPath(), started);
                return action();
            }
            finally
            {
                Monitor.Exit(_requestGate);
            }
        }
        catch (Exception ex)
        {
            LogRequestError(operation + " the locked session failed", ex);
            return failure;
        }
    }

    private sealed class RequestLease : IDisposable
    {
        private readonly Java.IO.RandomAccessFile _file;
        private readonly Java.Nio.Channels.FileChannel _channel;
        private readonly Java.Nio.Channels.FileLock _held;

        /// <summary>
        /// ctor
        /// </summary>
        private RequestLease(Java.IO.RandomAccessFile file, Java.Nio.Channels.FileChannel channel, Java.Nio.Channels.FileLock held)
        {
            _file = file;
            _channel = channel;
            _held = held;
        }

        public static RequestLease Acquire(string path, long started)
        {
            var file = new Java.IO.RandomAccessFile(path, "rw");
            var channel = default(Java.Nio.Channels.FileChannel);
            try
            {
                channel = file.Channel ?? throw new IOException("The session lock channel is unavailable.");
                while (true)
                {
                    var held = channel.TryLock();
                    if (held is not null)
                    {
                        return new RequestLease(file, channel, held);
                    }

                    if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= RequestLockWaitMs)
                    {
                        throw new TimeoutException("The session file lock timed out.");
                    }

                    Thread.Sleep(10);
                }
            }
            catch
            {
                try
                {
                    file.Close();
                }
                finally
                {
                    channel?.Dispose();
                    file.Dispose();
                }

                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                _held.Release();
            }
            finally
            {
                try
                {
                    _file.Close();
                }
                finally
                {
                    _held.Dispose();
                    _channel.Dispose();
                    _file.Dispose();
                }
            }
        }
    }

    private static void WriteRequestLocked(VpnRequest request)
    {
        try
        {
            WriteAtomic(RequestPath(), request);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the session failed: " + ex);
        }
    }

    /// <summary>
    /// Publishes a server definition for the running session.
    /// </summary>
    public static bool WriteTransportRefresh(TransportProxyRefresh refresh)
    {
        try
        {
            WriteAtomic(TransportRefreshPath(), refresh);
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the transport refresh failed: " + ex);
            return false;
        }
    }

    private static VpnRequest RefreshedRequest(VpnRequest request)
    {
        try
        {
            var path = TransportRefreshPath();
            if (!File.Exists(path))
            {
                return request;
            }

            using var stream = File.OpenRead(path);
            var refresh = JsonSerializer.Deserialize<TransportProxyRefresh>(stream);
            if (request.ProxyCandidates is { } candidates && refresh is not null)
            {
                var next = new List<ResolvedTransportProxy>(candidates.Count);
                foreach (var candidate in candidates)
                {
                    var (updated, failure) = refresh.ApplyTo(request.SessionId, request.Name, candidate, "");
                    if (failure.Length == 0)
                    {
                        next.Add(updated);
                    }
                }

                return request with { ProxyCandidates = next };
            }

            if (request.TransportProxy is not { } running)
            {
                var legacyFront = TransportProxyRefresh.LegacyFront(request.WsHost, request.WsPort, request.WsOffered);
                return refresh?.AppliesToLegacy(request.SessionId, request.Name, request.TransportProxy, legacyFront) == true
                    ? request with { WsHost = refresh.Front?.Address(), WsPort = refresh.Front?.Port ?? 0, WsOffered = refresh.Front?.Offered ?? false }
                    : request;
            }

            if (refresh?.AppliesTo(request.SessionId, request.Name, running.Record.Reference) != true)
            {
                return request;
            }

            var (proxy, fault) = refresh.ApplyTo(request.SessionId, request.Name, running, request.TransportProxyFault);
            if (fault.Length > 0)
            {
                return request with { TransportProxyFault = fault };
            }

            var front = proxy.Record.Proxy.Transport == "websocket" ? WsEndpoint.From(proxy) : (WsEndpoint?)null;
            return request with
            {
                TransportProxy = proxy, TransportProxyFault = "",
                WsHost = front?.Address(), WsPort = front?.Port ?? 0, WsOffered = front?.Offered ?? false,
            };
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the transport refresh failed: " + ex);
            return request;
        }
    }

    private static void WriteAtomic<T>(string path, T value)
    {
        var fresh = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var stream = File.Create(fresh))
            {
                JsonSerializer.Serialize(stream, value);
            }

            File.Move(fresh, path, true);
        }
        finally
        {
            if (File.Exists(fresh))
            {
                File.Delete(fresh);
            }
        }
    }

    /// <summary>
    /// Reads the session the last connect ran on, nothing once the user has taken the tunnel down.
    /// </summary>
    public static VpnRequest? ReadRequest() => WithRequest(ReadRequestLocked, default(VpnRequest), "reading");

    /// <summary>
    /// Updates the candidates used when an accepted session reconnects.
    /// </summary>
    public static void UpdateProxyCandidates(string sessionId, string name, IReadOnlyList<ResolvedTransportProxy> candidates) => WithRequest(() =>
    {
        var request = ReadRequestLocked();
        if (request is { ProxyCandidates: not null } && request.SessionId == sessionId && request.Name == name)
        {
            WriteValidatedRequestLocked(request with { ProxyCandidates = candidates });
        }

        return true;
    }, false, "updating proxy candidates");

    private sealed record RunningTransportState(int ProcessId, string SessionId, string Name, RunningTransportProxy Transport);

    /// <summary>
    /// Publishes the transport accepted by the VPN service.
    /// </summary>
    public static void WriteRunningTransport(string sessionId, string name, RunningTransportProxy transport) => WithRequest(() =>
    {
        WriteAtomic(RunningTransportPath(), new RunningTransportState(global::Android.OS.Process.MyPid(), sessionId, name, transport));
        VpnRestartMarker.AcceptSession(RestartRequiredPath(), sessionId);
        if (ReadMessage<VpnSessionRename>(SessionRenamePath()) is { } rename && rename.SessionId != sessionId)
        {
            File.Delete(SessionRenamePath());
        }

        if (ReadMessage<VpnSessionRenameAck>(SessionRenameAckPath()) is { } ack && ack.SessionId != sessionId)
        {
            File.Delete(SessionRenameAckPath());
        }

        return true;
    }, false, "publishing the running transport");

    /// <summary>
    /// Marks the accepted session for reconnect.
    /// </summary>
    public static string? MarkRestartRequired(string name) => WithRequest(() =>
    {
        var held = ReadRunningTransportState();
        if (held?.Name != name || held.SessionId.Length == 0)
        {
            return null;
        }

        try
        {
            VpnRestartMarker.Mark(RestartRequiredPath(), held.SessionId);
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("VpnBridge", error, "writing the accepted reconnect mark failed");
        }

        return held.SessionId;
    }, default(string), "marking the accepted session");

    /// <summary>
    /// Reads the reconnect mark of the accepted session.
    /// </summary>
    public static (string SessionId, bool Required)? ReadRestartRequirement(string name) => WithRequest<(string SessionId, bool Required)?>(() =>
    {
        var held = ReadRunningTransportState();
        if (held?.Name != name || held.SessionId.Length == 0)
        {
            return null;
        }

        return (held.SessionId, VpnRestartMarker.Required(RestartRequiredPath(), held.SessionId));
    }, null, "reading the accepted reconnect mark");

    /// <summary>
    /// Reads the transport accepted by the VPN service.
    /// </summary>
    public static RunningTransportProxy? ReadRunningTransport(string name)
    {
        var held = ReadRunningTransportState();
        return held?.Name == name ? held.Transport : null;
    }

    /// <summary>
    /// Removes the transport published by this VPN service.
    /// </summary>
    public static void ClearRunningTransport(string? sessionId = null) => WithRequest(() =>
    {
        if (ReadRunningTransportState() is { } held && held.ProcessId == global::Android.OS.Process.MyPid()
            && (sessionId is null || sessionId == held.SessionId))
        {
            File.Delete(RunningTransportPath());
        }

        return true;
    }, false, "clearing the running transport");

    /// <summary>
    /// Reads the accepted session by configuration name.
    /// </summary>
    public static VpnSessionLabel? ReadRunningSession(string name) => WithRequest(() =>
    {
        var held = ReadRunningTransportState();
        return held?.Name == name && !string.IsNullOrEmpty(held.SessionId)
            ? new VpnSessionLabel(held.SessionId, held.Name)
            : null;
    }, default(VpnSessionLabel), "reading the accepted session");

    /// <summary>
    /// Reads the accepted session by identifier.
    /// </summary>
    public static VpnSessionLabel? ReadRunningSessionById(string sessionId) => WithRequest(() =>
    {
        var held = ReadRunningTransportState();
        return sessionId.Length > 0 && held?.SessionId == sessionId
            ? new VpnSessionLabel(held.SessionId, held.Name)
            : null;
    }, default(VpnSessionLabel), "reading the accepted session identifier");

    /// <summary>
    /// Writes a session rename command.
    /// </summary>
    public static bool WriteSessionRename(VpnSessionRename rename) => WithRequest(() =>
    {
        WriteAtomic(SessionRenamePath(), rename);
        return true;
    }, false, "writing the session rename");

    /// <summary>
    /// Sends the session rename command.
    /// </summary>
    public static void RequestSessionRename(Context context) => context.SendBroadcast(Broadcast(context, ActionSessionRename));

    /// <summary>
    /// Reads the session rename command.
    /// </summary>
    public static VpnSessionRename? ReadSessionRename() => WithRequest(() => ReadMessage<VpnSessionRename>(SessionRenamePath()),
        default(VpnSessionRename), "reading the session rename");

    /// <summary>
    /// Renames the durable and accepted session.
    /// </summary>
    public static bool RenameRunningSession(VpnSessionRename rename) => WithRequest(() =>
    {
        var held = ReadRunningTransportState();
        var request = ReadRequestLocked();
        if (ReadMessage<VpnSessionRename>(SessionRenamePath()) != rename
            || held is null || held.ProcessId != global::Android.OS.Process.MyPid()
            || held.SessionId != rename.SessionId || held.Name != rename.OldName
            || request?.SessionId != rename.SessionId || rename.NewName.Length == 0)
        {
            return false;
        }

        WriteAtomic(RequestPath(), request with { Name = rename.NewName });
        WriteAtomic(RunningTransportPath(), held with { Name = rename.NewName });
        return true;
    }, false, "renaming the accepted session");

    /// <summary>
    /// Acknowledges the session rename command.
    /// </summary>
    public static void WriteSessionRenameAck(VpnSessionRename rename, bool applied) => WithRequest(() =>
    {
        if (ReadMessage<VpnSessionRename>(SessionRenamePath()) != rename)
        {
            return false;
        }

        WriteAtomic(SessionRenameAckPath(), new VpnSessionRenameAck(rename.RequestId, rename.SessionId, applied));
        if (ReadMessage<VpnSessionRename>(SessionRenamePath())?.RequestId == rename.RequestId)
        {
            File.Delete(SessionRenamePath());
        }

        return true;
    }, false, "acknowledging the session rename");

    /// <summary>
    /// Reads the acknowledgement of a session rename.
    /// </summary>
    public static VpnSessionRenameAck? ReadSessionRenameAck(VpnSessionRename rename) => WithRequest(() =>
    {
        var ack = ReadMessage<VpnSessionRenameAck>(SessionRenameAckPath());
        return ack?.RequestId == rename.RequestId && ack.SessionId == rename.SessionId ? ack : null;
    }, default(VpnSessionRenameAck), "reading the session rename acknowledgement");

    /// <summary>
    /// Removes the completed session rename command.
    /// </summary>
    public static void ClearSessionRename(VpnSessionRename rename) => WithRequest(() =>
    {
        if (ReadMessage<VpnSessionRename>(SessionRenamePath())?.RequestId == rename.RequestId)
        {
            File.Delete(SessionRenamePath());
        }

        if (ReadMessage<VpnSessionRenameAck>(SessionRenameAckPath())?.RequestId == rename.RequestId)
        {
            File.Delete(SessionRenameAckPath());
        }

        return true;
    }, false, "clearing the session rename");

    private static T? ReadMessage<T>(string path)
    {
        if (!File.Exists(path))
        {
            return default;
        }

        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream);
    }

    private static RunningTransportState? ReadRunningTransportState()
    {
        try
        {
            var path = RunningTransportPath();
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<RunningTransportState>(stream);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the running transport failed: " + ex);
            return null;
        }
    }

    private static VpnRequest? ReadRequestLocked()
    {
        try
        {
            var path = RequestPath();
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var request = JsonSerializer.Deserialize<VpnRequest>(stream);
            return request is { Config.Length: > 0 } ? request : null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the session failed: " + ex);
            return null;
        }
    }

    /// <summary>
    /// Whether the session of the last connect still waits on disk: nobody has taken the tunnel down.
    /// </summary>
    public static bool HasRequest() => ReadRequest() is not null;

    /// <summary>
    /// Drops the session, so a tunnel the user stopped stays down.
    /// </summary>
    public static void ClearRequest()
    {
        var cleared = WithRequest(() =>
        {
            File.Delete(RequestPath());
            File.Delete(RunningTransportPath());
            File.Delete(TransportRefreshPath());
            VpnRestartMarker.Clear(RestartRequiredPath());
            File.Delete(SessionRenamePath());
            File.Delete(SessionRenameAckPath());
            return true;
        }, false, "dropping");
        if (cleared)
        {
            RequestTransportRefresh(Application.Context);
        }
    }

    /// <summary>
    /// Writes the local proxy settings for the tunnel to listen by.
    /// </summary>
    public static void WriteProxy(LocalProxyOptions options)
    {
        try
        {
            using var stream = File.Create(ProxyPath());
            JsonSerializer.Serialize(stream, options);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the proxy settings failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the local proxy settings; a tunnel that never got any listens on nothing.
    /// </summary>
    public static LocalProxyOptions ReadProxy()
    {
        try
        {
            var path = ProxyPath();
            if (!File.Exists(path))
            {
                return new LocalProxyOptions();
            }

            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<LocalProxyOptions>(stream) ?? new LocalProxyOptions();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the proxy settings failed: " + ex);
            return new LocalProxyOptions();
        }
    }

    /// <summary>
    /// Asks a running tunnel to take the proxy settings again; a tunnel that is not running takes them at start.
    /// </summary>
    public static void RequestProxy(Context context) => context.SendBroadcast(Broadcast(context, ActionProxy));

    /// <summary>
    /// Writes the idle window for the tunnel to read.
    /// </summary>
    public static void WriteRouteTtl(int seconds)
    {
        try
        {
            File.WriteAllText(RouteTtlPath(), seconds.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the route ttl failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the idle window the head wrote; zero when unset.
    /// </summary>
    public static int ReadRouteTtl()
    {
        try
        {
            var path = RouteTtlPath();
            return File.Exists(path)
                && int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? seconds
                : 0;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the route ttl failed: " + ex);
            return 0;
        }
    }

    /// <summary>
    /// Asks a running tunnel to reapply the idle window.
    /// </summary>
    public static void RequestRouteTtl(Context context) => context.SendBroadcast(Broadcast(context, ActionRouteTtl));

    /// <summary>
    /// Hands a running tunnel the words of its notification.
    /// </summary>
    public static void RequestNotice(Context context, string words)
    {
        var intent = Broadcast(context, ActionNotice);
        intent.PutExtra(GeoVpnService.ExtraNotice, words);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Writes whether the listener came up and who holds a connection to it, for the head to show.
    /// </summary>
    public static void WriteProxyState(bool running, string error, IReadOnlyList<ProxyClientEntry>? clients = null)
    {
        try
        {
            var path = ProxyStatePath();
            var fresh = path + ".new";
            File.WriteAllText(fresh, $"{(running ? "1" : "0")}\n{error.ReplaceLineEndings(" ")}\n{ProxyClientEntry.ToRows(clients ?? [])}");
            File.Move(fresh, path, true);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the proxy state failed: " + ex);
        }
    }

    /// <summary>
    /// Reads what the tunnel said about its listener and the clients of it.
    /// </summary>
    public static (bool Running, string Error, IReadOnlyList<ProxyClientEntry> Clients) ReadProxyState()
    {
        try
        {
            var path = ProxyStatePath();
            if (!File.Exists(path))
            {
                return (false, string.Empty, []);
            }

            var lines = File.ReadAllLines(path);
            var running = lines.Length > 0 && lines[0] == "1";
            return (running, lines.Length > 1 ? lines[1] : string.Empty, running ? ProxyClientEntry.FromRows(lines.Skip(2)) : []);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the proxy state failed: " + ex);
            return (false, string.Empty, []);
        }
    }

    /// <summary>
    /// Writes what the relay holds for the head to read; a broadcast carries a stage, not a table.
    /// </summary>
    public static void WriteSessions(SessionReport report)
    {
        try
        {
            File.WriteAllText(SessionsPath(), report.ToPayload());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the relay snapshot failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the last snapshot the tunnel wrote; one older than the window says nothing about what runs now.
    /// </summary>
    public static SessionReport ReadSessions(int freshSeconds)
    {
        try
        {
            var path = SessionsPath();
            if (!File.Exists(path))
            {
                return SessionReport.Empty;
            }

            var report = SessionReport.Parse(File.ReadAllText(path));
            var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - report.UnixMs;
            return age >= 0 && age <= freshSeconds * 1000L ? report : SessionReport.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the relay snapshot failed: " + ex);
            return SessionReport.Empty;
        }
    }

    /// <summary>
    /// Drops the snapshot a stopped tunnel left behind.
    /// </summary>
    public static void ClearSessions()
    {
        try
        {
            File.Delete(SessionsPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the relay snapshot failed: " + ex);
        }
    }

    /// <summary>
    /// Keeps an event the tunnel told, for a head that was not there to hear it.
    /// </summary>
    public static void KeepNote(string source, string text)
    {
        try
        {
            lock (_recentGate)
            {
                _recent ??= [.. ReadRecent().Split('\n', StringSplitOptions.RemoveEmptyEntries)];
                _recent.Add(LogLine.Compose(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), NoteLevel, source, text));
                if (_recent.Count > RecentRows)
                {
                    _recent.RemoveRange(0, _recent.Count - RecentRows);
                }

                var path = RecentPath();
                File.WriteAllText(path + ".new", string.Join('\n', _recent) + "\n");
                File.Move(path + ".new", path, true);
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "keeping an event of the tunnel failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the events the tunnel kept, one row a line.
    /// </summary>
    public static string ReadRecent()
    {
        try
        {
            var path = RecentPath();
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the events of the tunnel failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Writes what the session went through for the head to read.
    /// </summary>
    public static void WriteMarks(string payload)
    {
        try
        {
            File.WriteAllText(MarksPath(), payload);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the marks of the session failed: " + ex);
        }
    }

    /// <summary>
    /// Reads what the session went through, as the tunnel last wrote it.
    /// </summary>
    public static string ReadMarks()
    {
        try
        {
            var path = MarksPath();
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the marks of the session failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Leaves the probe for the tunnel to run.
    /// </summary>
    public static void WriteProbe(ProbeRequest request)
    {
        try
        {
            using var stream = File.Create(ProbePath());
            JsonSerializer.Serialize(stream, request);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the probe failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the probe the head left, nothing when there is none.
    /// </summary>
    public static ProbeRequest? ReadProbe()
    {
        try
        {
            var path = ProbePath();
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var request = JsonSerializer.Deserialize<ProbeRequest>(stream);
            return request is { Target.Length: > 0 } ? request : null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the probe failed: " + ex);
            return null;
        }
    }

    /// <summary>
    /// Drops the probe, so a tunnel that starts later does not run it again.
    /// </summary>
    public static void ClearProbe()
    {
        try
        {
            File.Delete(ProbePath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the probe failed: " + ex);
        }
    }

    /// <summary>
    /// Writes what the probe measured for the head to read.
    /// </summary>
    public static void WriteProbeResult(string payload)
    {
        try
        {
            File.WriteAllText(ProbeResultPath(), payload);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the probe result failed: " + ex);
        }
    }

    /// <summary>
    /// Reads what the probe measured, an empty string while it is still running.
    /// </summary>
    public static string ReadProbeResult()
    {
        try
        {
            var path = ProbeResultPath();
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the probe result failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Drops the result, so the next probe is not answered with the last one.
    /// </summary>
    public static void ClearProbeResult()
    {
        try
        {
            File.Delete(ProbeResultPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the probe result failed: " + ex);
        }
    }

    /// <summary>
    /// Asks a running tunnel to take the probe the head left.
    /// </summary>
    public static void RequestProbe(Context context) => context.SendBroadcast(Broadcast(context, ActionProbe));

    /// <summary>
    /// Оставляет серверы карточек тоннельному процессу.
    /// </summary>
    public static void WriteCards(CardsRequest request)
    {
        try
        {
            using var stream = File.Create(CardsPath());
            JsonSerializer.Serialize(stream, request);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the card servers failed: " + ex);
        }
    }

    /// <summary>
    /// Читает серверы карточек, оставленные головой; ничего, когда их нет.
    /// </summary>
    public static CardsRequest? ReadCards()
    {
        try
        {
            var path = CardsPath();
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var request = JsonSerializer.Deserialize<CardsRequest>(stream);
            return request is { Servers.Count: > 0 } ? request : null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the card servers failed: " + ex);
            return null;
        }
    }

    /// <summary>
    /// Снимает заказ, чтобы поднявшийся позже туннель не мерил его заново.
    /// </summary>
    public static void ClearCards()
    {
        try
        {
            File.Delete(CardsPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the card servers failed: " + ex);
        }
    }

    /// <summary>
    /// Пишет измеренное по карточкам для головы.
    /// </summary>
    public static void WriteCardsResult(string payload)
    {
        try
        {
            File.WriteAllText(CardsResultPath(), payload);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the card result failed: " + ex);
        }
    }

    /// <summary>
    /// Читает измеренное по карточкам; пустая строка, пока замер идёт.
    /// </summary>
    public static string ReadCardsResult()
    {
        try
        {
            var path = CardsResultPath();
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the card result failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Снимает ответ, чтобы следующий замер не получил прошлый.
    /// </summary>
    public static void ClearCardsResult()
    {
        try
        {
            File.Delete(CardsResultPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the card result failed: " + ex);
        }
    }

    /// <summary>
    /// Просит поднятый туннель померить серверы карточек, оставленные головой.
    /// </summary>
    public static void RequestCards(Context context) => context.SendBroadcast(Broadcast(context, ActionCards));

    /// <summary>
    /// Subscribes to readings for a visible card.
    /// </summary>
    public static void RequestWatch(Context context, string watch, string? config)
    {
        var intent = Broadcast(context, ActionWatch);
        intent.PutExtra(ExtraLinkWatch, watch);
        intent.PutExtra(ExtraLinkConfig, config);
        context.SendBroadcast(intent);
    }

    /// <summary>
    /// Asks the service to read its transport refresh.
    /// </summary>
    public static void RequestTransportRefresh(Context context) => context.SendBroadcast(Broadcast(context, ActionTransportRefresh));

    /// <summary>
    /// Leaves the configuration to move to for the tunnel to ask its server.
    /// </summary>
    public static void WriteSwitch(SwitchRequest request)
    {
        try
        {
            using var stream = File.Create(SwitchPath());
            JsonSerializer.Serialize(stream, request);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the switch failed: " + ex);
        }
    }

    /// <summary>
    /// Reads the configuration the head left, nothing when there is none.
    /// </summary>
    public static SwitchRequest? ReadSwitch()
    {
        try
        {
            var path = SwitchPath();
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = File.OpenRead(path);
            var request = JsonSerializer.Deserialize<SwitchRequest>(stream);
            return request is { Config.Length: > 0 } ? request : null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the switch failed: " + ex);
            return null;
        }
    }

    /// <summary>
    /// Drops the configuration, so a tunnel that starts later does not ask about it.
    /// </summary>
    public static void ClearSwitch()
    {
        try
        {
            File.Delete(SwitchPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the switch failed: " + ex);
        }
    }

    /// <summary>
    /// Writes what the server said for the head to read.
    /// </summary>
    public static void WriteSwitchResult(string verdict)
    {
        try
        {
            File.WriteAllText(SwitchResultPath(), verdict);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "writing the switch verdict failed: " + ex);
        }
    }

    /// <summary>
    /// Reads what the server said, an empty string while it is still being asked.
    /// </summary>
    public static string ReadSwitchResult()
    {
        try
        {
            var path = SwitchResultPath();
            return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "reading the switch verdict failed: " + ex);
            return string.Empty;
        }
    }

    /// <summary>
    /// Drops the verdict, so the next switch is not answered with the last one.
    /// </summary>
    public static void ClearSwitchResult()
    {
        try
        {
            File.Delete(SwitchResultPath());
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("VpnBridge", "dropping the switch verdict failed: " + ex);
        }
    }

    /// <summary>
    /// Asks a running tunnel to take the switch the head left.
    /// </summary>
    public static void RequestSwitch(Context context) => context.SendBroadcast(Broadcast(context, ActionSwitch));

    private static Intent Broadcast(Context context, string action)
    {
        var intent = new Intent(action);
        intent.SetPackage(context.PackageName);
        return intent;
    }

    private static string PlanPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", PlanFile);

    private static string PlanStampPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", PlanStampFile);

    private static string ProxyPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", ProxyFile);

    private static string ProxyStatePath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", ProxyStateFile);

    private static string SessionsPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", SessionsFile);

    private static string RequestPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RequestFile);

    private static string RunningTransportPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RunningTransportFile);

    private static string RestartRequiredPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RestartRequiredFile);

    private static string SessionRenamePath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", SessionRenameFile);

    private static string SessionRenameAckPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", SessionRenameAckFile);

    private static string RequestLockPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RequestLockFile);

    private static string TransportRefreshPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", TransportRefreshFile);

    private static string RouteTtlPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RouteTtlFile);

    private static string ProbePath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", ProbeFile);

    private static string ProbeResultPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", ProbeResultFile);

    private static string CardsPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", CardsFile);

    private static string CardsResultPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", CardsResultFile);

    private static string SwitchPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", SwitchFile);

    private static string SwitchResultPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", SwitchResultFile);

    private static string StagePath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", StageFile);

    private static string RecentPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", RecentFile);

    private static string MarksPath() =>
        Path.Combine(Application.Context.FilesDir?.AbsolutePath ?? ".", MarksFile);

    /// <summary>
    /// Receiver handing every broadcast to a delegate.
    /// </summary>
    public sealed class Listener : BroadcastReceiver
    {
        /// <summary>
        /// Called with each broadcast received.
        /// </summary>
        public Action<Intent>? Handler { get; set; }

        /// <inheritdoc/>
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (intent is not null)
            {
                Handler?.Invoke(intent);
            }
        }
    }
}
