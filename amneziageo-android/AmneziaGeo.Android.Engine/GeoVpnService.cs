using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Net;
using Android.OS;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using Java.Net;
using IPAddress = System.Net.IPAddress;
using IPEndPoint = System.Net.IPEndPoint;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Tunnel lifecycle stage reported to the head.
/// </summary>
public enum VpnStage
{
    Connecting,
    Connected,
    Disconnected,
    Failed,
}

/// <summary>
/// Hosts the AmneziaWG tunnel over Android VpnService: builds the tun, applies the UAPI config to
/// amneziawg-go, and protects the handshake socket. Runs in its own process, so what stays in memory
/// behind a closed window is the tunnel alone. Raises the last session by itself where the system starts
/// it with a bare intent: always-on, a boot, and a process the system killed all arrive that way.
/// </summary>
[Service(
    Name = "org.amneziageo.android.GeoVpnService",
    Permission = "android.permission.BIND_VPN_SERVICE",
    Exported = false,
    Process = ":vpn",
    ForegroundServiceType = ForegroundService.TypeSpecialUse)]
[IntentFilter(new[] { "android.net.VpnService" })]
public sealed partial class GeoVpnService : VpnService
{
    /// <summary>
    /// Whether the service lives in this process.
    /// </summary>
    public static bool Alive { get; private set; }

    /// <summary>
    /// Start action carrying the config text and session name.
    /// </summary>
    public const string ActionConnect = "org.amneziageo.android.CONNECT";
    public const string ExtraSessionId = "sessionId";

    /// <summary>
    /// Start action tearing the tunnel down.
    /// </summary>
    public const string ActionDisconnect = "org.amneziageo.android.DISCONNECT";

    /// <summary>
    /// Config text extra key.
    /// </summary>
    public const string ExtraConfig = "config";

    /// <summary>
    /// Session name extra key.
    /// </summary>
    public const string ExtraName = "name";

    /// <summary>
    /// Per-app split mode extra: "include" (only these apps tunneled) or "exclude" (these apps bypass).
    /// </summary>
    public const string ExtraAppMode = "app-mode";

    /// <summary>
    /// Per-app package-name list extra.
    /// </summary>
    public const string ExtraAppList = "app-list";

    /// <summary>
    /// Package-name list extra for the applications the tunnel leaves alone: their sockets stay off the tun and
    /// the system shows them no vpn at all.
    /// </summary>
    public const string ExtraBypassApps = "bypass-apps";

    /// <summary>
    /// Tunnel MTU extra; absent or 0 takes the MTU from the config text.
    /// </summary>
    public const string ExtraMtu = "mtu";

    /// <summary>
    /// How the MTU is picked: 0 auto, 1 from the config text, 2 the size above.
    /// </summary>
    public const string ExtraMtuMode = "mtu-mode";

    /// <summary>
    /// WebSocket front extra: a host or a whole wss:// URL. Absent leaves the tunnel on plain UDP.
    /// </summary>
    public const string ExtraWsHost = "ws-host";

    /// <summary>
    /// WebSocket front port extra.
    /// </summary>
    public const string ExtraWsPort = "ws-port";

    /// <summary>
    /// WebSocket front extra: the front is the one the server of the config offers, and the token proves its keys.
    /// </summary>
    public const string ExtraWsOffered = "ws-offered";

    public const string ExtraTransportProxy = "transport-proxy";

    /// <summary>
    /// IPv6 opt-in extra. Off by default: a peer that hands out an address but routes no IPv6 turns every
    /// v6-capable name into a stall, and a family the tun does not carry is unreachable rather than leaked.
    /// </summary>
    public const string ExtraIpv6 = "ipv6";

    /// <summary>
    /// Уровень, на котором движок пишет о себе: молчит, только ошибки, каждое решение.
    /// </summary>
    public const string ExtraEngineLog = "engine-log";

    /// <summary>
    /// Whether a stream to a direct range leaves on a protected socket instead of riding the tunnel.
    /// </summary>
    public const string ExtraDirectTcp = "direct-tcp";

    /// <summary>
    /// Whether the network the device sits on stays inside the tun and leaves it on a protected socket.
    /// </summary>
    public const string ExtraLocalInTunnel = "local-in-tunnel";

    /// <summary>
    /// Whether the hot direct addresses are left outside the tun by name; API 33 and above.
    /// </summary>
    public const string ExtraExcludeRoutes = "exclude-routes";

    /// <summary>
    /// The words of the notification in the language of the window, as JSON.
    /// </summary>
    public const string ExtraNotice = "notice";

    /// <summary>
    /// The port the server sends its signal to disconnect to, 0 when it sends none.
    /// </summary>
    public const string ExtraSignalPort = "signal-port";

    /// <summary>
    /// The addresses of the server the signal to disconnect comes from.
    /// </summary>
    public const string ExtraSignalFrom = "signal-from";
    public const string ExtraAllowSignalDisconnect = "allow-signal-disconnect";

    /// <summary>
    /// The addresses of the bases of rules and updates, knocked at outside the tunnel once it stops carrying.
    /// </summary>
    public const string ExtraBases = "bases";

    /// <summary>
    /// Whether a session that has stood is taken down by nothing but the user.
    /// </summary>
    public const string ExtraHoldTraffic = "hold-traffic";

    /// <summary>
    /// The name servers the names through the tunnel are asked of, as the head picked them.
    /// </summary>
    public const string ExtraVpnDns = "vpn-dns";

    /// <summary>
    /// Whether the names through the tunnel are left to the network of the device.
    /// </summary>
    public const string ExtraVpnDnsNetwork = "vpn-dns-network";

    private const string ProxyHost = "127.0.0.1";
    private const int ReportIntervalMs = 15_000;
    private const int HiddenSessionsIntervalMs = 45_000;
    // How many reports pass between two lines about the memory of the process.
    private const int MemoryEveryReports = 4;
    // How much free memory the engine may hold before it is told to give it back.
    private const long EngineReturnBytes = 16L * 1024 * 1024;
    // How many reports after a raise the engine is told to collect and give its memory back.
    private const int EngineTrimReports = 3;
    private const int LinkIntervalMs = 5_000;
    // How long the tunnel may stay unvalidated before that is noted.
    private const int UnvalidatedNoteSeconds = 30;
    // Screen-off time below which waking is not noted, and how long after waking the session is looked at again.
    private const int WakeNoteMs = 60_000;
    private const int WakeFollowMs = 20_000;
    // How long renewed session keys wait for their first answer while the head is told no handshake.
    private const int RenewHoldMs = 20_000;
    private const int HandshakeWaitSeconds = 30;
    // How long the server of a configuration the head wants to move to is waited for.
    private const int SwitchWaitMs = 7_000;
    private const int SwitchBudgetMs = 13_000;
    private const int AlternateWaitMs = 5_000;
    private static readonly TimeSpan _manualNodeHelloTimeout = TimeSpan.FromSeconds(10);
    private const int HandshakePollMs = 500;
    private const int TrafficWaitSeconds = 20;
    private const string HotFile = "hot-direct.txt";
    private const int HotMax = 1024;
    // Decided addresses carried into the next session, and the file they wait in.
    private const string LiveFile = "live-cache.txt";
    // The addresses the names the route table holds came back with, for the next connect of the same names.
    private const string NamesFile = "names.txt";
    private const int LiveMax = 2048;
    private const int HotTtlSeconds = 3600;
    private const int KeepaliveSeconds = 25;
    private const int NameBudgetMs = 15_000;
    private const int TcpProtocol = 6;
    private const int OwnerOther = 0;
    private const int OwnerSelf = 1;
    private const int OwnerNamed = 2;
    private const int OwnerHoldMs = 3_000;
    private const int OwnersHeld = 4096;
    // How long an address refused by name waits before the engine takes it, so a burst of them costs one rebuild.
    private const int RefusedDelayMs = 1_000;
    private const int RefusedHeld = 1024;
    private const int ExitDelayMs = 1_000;

    // Ends the process after the service is gone. An empty cached process keeps the whole runtime resident, and the
    // head reads a live tunnel off the process list.
    private static readonly Handler _exit = new(Looper.MainLooper!);

    // Pushes the alarm of the guard ahead while a session is wanted.
    private readonly Handler _guard = new(Looper.MainLooper!);
    private readonly Handler _starter = new(Looper.MainLooper!);
    private Task _startup = Task.CompletedTask;
    private int _startGeneration;
    private int _pendingStarts;

    private readonly ConcurrentDictionary<int, string> _packages = new();
    private readonly ConcurrentDictionary<(int Protocol, uint Source, ushort SourcePort, uint Destination, ushort DestinationPort), (int Verdict, long Until)> _owners = new();
    private readonly HashSet<string> _tunnelApps = new(StringComparer.Ordinal);
    private readonly HashSet<string> _refused = new(StringComparer.Ordinal);
    private string _verdicts = string.Empty;
    private int _refusing;
    private int _handle = -1;
    private int _proxyPort;
    private ConnectivityManager? _connectivity;
    private WsCarrier? _carrier;
    private XHttpEngine? _xhttp;

    // How long a question to the server about where its websocket front stands may take.
    private const int FrontAskWaitMs = 15_000;

    // Where the knocks go once the tunnel stops carrying: the server or front the engine dials and the port to knock
    // at, and the bases of rules and updates the head named with the addresses they resolved to while it carried.
    private (System.Net.IPAddress? Server, int Port) _reach;
    private string[] _baseUrls = [];
    private IReadOnlyList<System.Net.IPEndPoint> _bases = [];
    private ProxyRelay? _relay;
    private SessionReport? _routed;
    private LocalProxyServer? _proxy;
    private readonly object _proxyGate = new();
    private string _proxyClients = string.Empty;
    private TunShape? _shape;
    private readonly object _swapGate = new();
    private IReadOnlyList<string> _excluded = [];
    private bool _liveTun;
    private int _ttlSeconds = 300;
    private VpnBridge.Listener? _proxySettings;
    private VpnBridge.Listener? _routeTtl;
    private VpnBridge.Listener? _probes;
    private VpnBridge.Listener? _cards;
    private VpnBridge.Listener? _switches;
    private VpnBridge.Listener? _watches;
    private IDisposable? _linkObservation;
    private VpnBridge.Listener? _notices;
    private VpnBridge.Listener? _transportUpdates;
    private VpnBridge.Listener? _sessionRenames;
    private volatile LinkLossProbe? _loss;
    private CancellationTokenSource? _reports;
    private long _reportedTunnelBytes;
    private long _sessionsWrittenAt;
    private volatile bool _reportWindowShown;
    private CancellationTokenSource? _keepalive;

    // Where the session takes the signal of its server to disconnect; null when the server sends none.
    private volatile SignalPlace? _signal;
    private VpnBridge.Listener? _queries;
    private VpnBridge.Listener? _stops;
    private ConnectivityManager.NetworkCallback? _underlay;

    // The watch of every network of the device, and the looks at which they are read.
    private ConnectivityManager.NetworkCallback? _networks;
    private readonly NetworkLooks _networkLooks = new();

    // The network under the tunnel the session stands on.
    private string? _underKey;
    private List<string> _carved = [];

    // Set when the engine refused to decide on the packet, so the next raise carves the local network out again.
    private bool _localCarveForced;
    private int _reraising;

    // What takes the dial in flight back, and its failed attempts in a row as the head is told them.
    private CancellationTokenSource? _dial;
    private int _retry;
    private DialPathIssue _retryPathIssue;

    // The dial in flight; the next one starts once it has ended.
    private readonly object _dialGate = new();
    private Task _dialing = Task.CompletedTask;
    private VpnRequest? _dialRequest;
    private string? _activeVpnId;
    private VpnPriorityEntry? _dialNode;
    private bool _dialRepair;
    private readonly object _releaseGate = new();

    // What ends the pause between two attempts, and the network the pause began on.
    private CancellationTokenSource? _wake;
    private string? _wakeKey;

    // The ladder a link that has stopped carrying is repaired by: another source port for the engine, then the
    // session raised again.
    private readonly LinkRecovery _recovery = new([RecoveryStep.Rebind, RecoveryStep.Restart]);

    // What the session went through since it came up, written where the head reads it for its archive.
    private readonly SessionMarks _session = new();

    // Server names and the IPv4 addresses they resolved to last.
    private static readonly ConcurrentDictionary<(string Network, string Host), IPAddress[]> _resolvedHosts = new();
    private static readonly ConcurrentDictionary<(string Network, string Host), IPAddress> _answeredHosts = new();
    private VpnStage _stage = VpnStage.Disconnected;

    // What the notification says and of which configuration, the line it showed last and since when the stage stands.
    private NoticeWords _notice = NoticeWords.Plain;
    private volatile bool _foregroundStarted;
    private string _noticeName = "AmneziaGeo";
    private string _noticeText = string.Empty;
    private long _stageSince;
    private LinkReading _noticeReading = LinkReading.Empty;
    private volatile bool _screenOn = true;

    // Set while the session was raised or raised again with no head asking for it.
    private bool _unattended;

    // Whether the session is taken down by the user alone, a second descriptor of the tun that keeps it on the
    // device while no engine reads it, the parts that tun was built from, and whether this process is bound to
    // the network under the device.
    private readonly LeakHold _hold = new();
    private readonly object _heldGate = new();
    private ParcelFileDescriptor? _heldTun;
    private string _heldParts = string.Empty;
    private bool _heldPrepared;
    private sealed record Preparation(string Session, IBinder Source);
    private volatile Preparation? _preparation;

    private IBinder? PreparedSource(string session)
    {
        var current = _preparation;
        return current?.Session == session ? current.Source : null;
    }
    private bool _boundPast;

    // One notification is posted at a time, and none of a stage once the tunnel has left its last word.
    private readonly object _noticeGate = new();
    private bool _noticeDown;
    private string? _detail;
    private string? _reason;

    // The link last told to the head, told again to a head that asks after a restart.
    private long _linkHandshake;
    private LinkReading _linkReading = LinkReading.Empty;

    // Sleep since boot at the last look, the handshake it is counted from, and the sleep that stood at that handshake.
    private readonly object _sleepGate = new();
    private long _sleepSeen = -1;
    private long _answered;
    private long _sleepAtAnswer;

    // The handshake whose keys were renewed, and until when the head is told none.
    private long _renewedAfter;
    private long _renewUntil;

    // The age the config of the session renews its keys at, 0 when it names none.
    private int _rekeySeconds;

    // What the notes last said about the networks, kept across sessions so a raise does not repeat it.
    private string? _underNoted;
    private string? _privateDnsNoted;

    // When the tunnel was first seen unvalidated, and whether that is noted.
    private long _unvalidatedSince;
    private bool _unvalidatedNoted;

    // When the screen went off, on the clock that counts sleep and on the one that does not.
    private long _screenOffElapsed = -1;
    private long _screenOffUptime;
    private VpnBridge.Listener? _screen;

    // The thread the screen broadcasts are taken on.
    private HandlerThread? _side;

    /// <inheritdoc/>
    public override void OnCreate()
    {
        base.OnCreate();
        Alive = true;
        _screenOn = (GetSystemService(PowerService) as PowerManager)?.IsInteractive ?? true;
        _queries = new VpnBridge.Listener { Handler = Answer };
        VpnBridge.Listen(this, _queries, VpnBridge.ActionQuery);
        _stops = new VpnBridge.Listener { Handler = HandleStop };
        VpnBridge.Listen(this, _stops, VpnBridge.ActionStop);
        _proxySettings = new VpnBridge.Listener { Handler = _ => ApplyProxy() };
        VpnBridge.Listen(this, _proxySettings, VpnBridge.ActionProxy);
        _routeTtl = new VpnBridge.Listener { Handler = _ => ApplyRouteTtl() };
        VpnBridge.Listen(this, _routeTtl, VpnBridge.ActionRouteTtl);
        _probes = new VpnBridge.Listener { Handler = RunProbe };
        VpnBridge.Listen(this, _probes, VpnBridge.ActionProbe);
        _cards = new VpnBridge.Listener { Handler = RunCards };
        VpnBridge.Listen(this, _cards, VpnBridge.ActionCards);
        _switches = new VpnBridge.Listener { Handler = RunSwitch };
        VpnBridge.Listen(this, _switches, VpnBridge.ActionSwitch);
        _watches = new VpnBridge.Listener { Handler = Watch };
        VpnBridge.Listen(this, _watches, VpnBridge.ActionWatch);
        _notices = new VpnBridge.Listener { Handler = TakeNotice };
        VpnBridge.Listen(this, _notices, VpnBridge.ActionNotice);
        _transportUpdates = new VpnBridge.Listener { Handler = _ => RefreshTransport() };
        VpnBridge.Listen(this, _transportUpdates, VpnBridge.ActionTransportRefresh);
        _sessionRenames = new VpnBridge.Listener { Handler = _ => RenameSession() };
        VpnBridge.Listen(this, _sessionRenames, VpnBridge.ActionSessionRename);
        WatchUnderlay();
        _screen = new VpnBridge.Listener { Handler = OnScreen };
        var side = new HandlerThread("ageo-screen");
        side.Start();
        _side = side;
        var screens = new Handler(side.Looper!);
        VpnBridge.Listen(this, _screen, Intent.ActionScreenOff, screens);
        VpnBridge.Listen(this, _screen, Intent.ActionScreenOn, screens);
    }

    /// <inheritdoc/>
    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionDisconnect)
        {
            _exit.RemoveCallbacksAndMessages(null);
            Stop();
            return StartCommandResult.NotSticky;
        }

        _exit.RemoveCallbacksAndMessages(null);
        if (!_foregroundStarted)
        {
            _stageSince = Java.Lang.JavaSystem.CurrentTimeMillis();
            if (!StartForegroundNotification())
            {
                Teardown(VpnStage.Failed, "foreground refused", nameof(ConnectFailureReason.ServiceStartFailed));
                return StartCommandResult.NotSticky;
            }
        }

        var command = intent is null ? null : new Intent(intent);
        var previous = _startup;
        var generation = _startGeneration;
        _pendingStarts++;
        _startup = Task.Run(() => PrepareStartAsync(previous, command, flags, startId, generation));
        return StartCommandResult.RedeliverIntent;
    }

    private async Task PrepareStartAsync(
        Task previous,
        Intent? command,
        StartCommandFlags flags,
        int startId,
        int generation)
    {
        using (command)
        {
            await previous.ConfigureAwait(false);
            if (generation != Volatile.Read(ref _startGeneration))
            {
                return;
            }

            try
            {
                var redelivery = (flags & StartCommandFlags.Redelivery) != 0;
                var explicitConnect = !redelivery && command?.Action == ActionConnect;
                var sessionId = command?.GetStringExtra(ExtraSessionId);
                var name = command?.GetStringExtra(ExtraName);
                var (carried, invalidProxy) = redelivery ? (default(VpnRequest), false) : Carried(command);
                var asked = carried is not null && !redelivery;
                var start = VpnBridge.TakeStartRequest(carried, redelivery, sessionId, name, invalidProxy);
                var plan = start.Request is null ? null : VpnBridge.ReadPlan();
                var source = explicitConnect && command is not null ? PreparedTunnel.Source(command) : null;
                _starter.Post(() =>
                {
                    if (generation != _startGeneration)
                    {
                        return;
                    }

                    _pendingStarts--;
                    AcceptStart(start, plan, startId, explicitConnect, asked, source);
                });
            }
            catch (Exception ex)
            {
                using var error = Java.Lang.Throwable.FromException(ex);
                global::Android.Util.Log.Error("GeoVpnService", "preparing the session failed", error);
                _starter.Post(() =>
                {
                    if (generation == _startGeneration)
                    {
                        Teardown(VpnStage.Failed, "session unavailable", nameof(ConnectFailureReason.ServiceStartFailed));
                    }
                });
            }
        }
    }

    private void CancelStarts()
    {
        Interlocked.Increment(ref _startGeneration);
        _pendingStarts = 0;
    }

    private void AcceptStart(
        (VpnBridge.StartOutcome Outcome, VpnRequest? Request) start,
        GeoRoutingPlan? plan,
        int startId,
        bool explicitConnect,
        bool asked,
        IBinder? source)
    {
        if (start.Outcome is VpnBridge.StartOutcome.Superseded or VpnBridge.StartOutcome.Duplicate)
        {
            if (_stage is not (VpnStage.Connecting or VpnStage.Connected))
            {
                StopSelf(startId);
                return;
            }

            return;
        }

        if (start.Outcome == VpnBridge.StartOutcome.Unavailable)
        {
            Teardown(VpnStage.Failed, "session unavailable", nameof(ConnectFailureReason.ServiceStartFailed));
            return;
        }

        if (start.Outcome is VpnBridge.StartOutcome.InvalidProxy or VpnBridge.StartOutcome.Failed)
        {
            Teardown(VpnStage.Failed, "bad-request", nameof(ConnectFailureReason.TransportRejected));
            return;
        }

        var request = start.Request;
        if (request is null || plan is null)
        {
            if (explicitConnect)
            {
                Teardown(VpnStage.Failed, "no config", nameof(ConnectFailureReason.ConfigMissing));
            }
            else
            {
                // The user has no session to raise: a failure here would only make the system try again.
                StopSelf(startId);
            }

            return;
        }

        if (request.TransportProxyFault is { Length: > 0 } fault)
        {
            Teardown(VpnStage.Failed, fault, nameof(ConnectFailureReason.TransportRejected));
            return;
        }

        // The dial this connect replaces is taken back before the head hears of the new one.
        Interlocked.Exchange(ref _dial, null)?.Cancel();
        // A request the system delivers again after the process died is not one the head has just made.
        _unattended = !asked;
        _preparation = source is null ? null : new Preparation(request.SessionId, source);
        _hold.Set(request.HoldTraffic);
        if (_unattended)
        {
            _hold.Raised();
        }
        _notice = request.Notice ?? NoticeWords.Plain;
        _noticeName = request.Name;
        _baseUrls = request.Bases ?? [];
        _stageSince = Java.Lang.JavaSystem.CurrentTimeMillis();
        TunnelNotices.Cancel(this, TunnelNotices.StoppedId);
        if (!StartForegroundNotification())
        {
            Teardown(VpnStage.Failed, "foreground refused", nameof(ConnectFailureReason.ServiceStartFailed));
            return;
        }

        _retry = 0;
        _retryPathIssue = DialPathIssue.None;
        _session.Closed();
        KeepMarks();
        Publish(VpnStage.Connecting, request.Name);

        // A connect the user asked for is a fresh start, whatever the previous session was being repaired for.
        _recovery.Reset();

        // A session the head asked for starts the count of the guard anew.
        if (asked)
        {
            TunnelGuard.Stood(this);
        }

        _guard.RemoveCallbacksAndMessages(null);
        PushGuard();
        Dial(plan, request, repair: false);
    }

    /// <inheritdoc/>
    public override void OnDestroy()
    {
        CancelStarts();
        VpnBridge.ClearRunningTransport();
        Alive = false;
        _guard.RemoveCallbacksAndMessages(null);
        Interlocked.Exchange(ref _dial, null)?.Cancel();
        Release();
        Unhold();

        // A service stopped from outside says goodbye itself, or the head keeps showing a tunnel that is gone.
        if (_stage is VpnStage.Connecting or VpnStage.Connected)
        {
            _session.Closed();
            KeepMarks();
            Publish(VpnStage.Disconnected, null);
        }

        if (_queries is not null)
        {
            UnregisterReceiver(_queries);
            _queries = null;
        }

        if (_stops is not null)
        {
            UnregisterReceiver(_stops);
            _stops = null;
        }

        if (_proxySettings is not null)
        {
            UnregisterReceiver(_proxySettings);
            _proxySettings = null;
        }

        if (_routeTtl is not null)
        {
            UnregisterReceiver(_routeTtl);
            _routeTtl = null;
        }

        if (_notices is not null)
        {
            UnregisterReceiver(_notices);
            _notices = null;
        }

        if (_transportUpdates is not null)
        {
            UnregisterReceiver(_transportUpdates);
            _transportUpdates = null;
        }

        if (_sessionRenames is not null)
        {
            UnregisterReceiver(_sessionRenames);
            _sessionRenames = null;
        }

        if (_probes is not null)
        {
            UnregisterReceiver(_probes);
            _probes = null;
        }

        if (_cards is not null)
        {
            UnregisterReceiver(_cards);
            _cards = null;
        }

        if (_watches is not null)
        {
            UnregisterReceiver(_watches);
            _watches = null;
        }

        if (_switches is not null)
        {
            UnregisterReceiver(_switches);
            _switches = null;
        }

        if (_screen is not null)
        {
            UnregisterReceiver(_screen);
            _screen = null;
        }

        _side?.QuitSafely();
        _side = null;

        DropUnderlayWatch();

        base.OnDestroy();
        _exit.PostDelayed(Exit, ExitDelayMs);
    }

    /// <inheritdoc/>
    public override void OnRevoke()
    {
        Stop();
        base.OnRevoke();
    }

    // Follows the networks under the tunnel. Android fixes a tun's routes when it is established, so the carve-out
    // that keeps the device on its own segment goes stale as soon as the box joins another network.
    private void WatchUnderlay()
    {
        try
        {
            var manager = (ConnectivityManager?)GetSystemService(ConnectivityService);
            if (manager is null)
            {
                return;
            }

            var watch = new UnderlayWatch { Changed = OnUnderlayChanged };
            manager.RegisterDefaultNetworkCallback(watch);
            _underlay = watch;
            var every = new NetworkWatch { Looks = _networkLooks };
            if (new NetworkRequest.Builder().RemoveCapability(NetCapability.NotVpn)?.Build() is { } request)
            {
                manager.RegisterNetworkCallback(request, every);
                _networks = every;
            }
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "watching the network under the tunnel failed: " + ex);
        }
    }

    private void DropUnderlayWatch()
    {
        foreach (var watch in new[] { _underlay, _networks })
        {
            if (watch is null)
            {
                continue;
            }

            try
            {
                ((ConnectivityManager?)GetSystemService(ConnectivityService))?.UnregisterNetworkCallback(watch);
            }
            catch (Java.Lang.Exception ex)
            {
                global::Android.Util.Log.Warn("GeoVpnService", "dropping the network watch failed: " + ex);
            }
        }

        _underlay = null;
        _networks = null;
    }

    // Only a local network the tun swallows is worth acting on: a carve-out left over from the previous network costs
    // nothing, while a segment the tun covers takes away the router, the printer and everything else beside the box.
    private void OnUnderlayChanged()
    {
        WakeDial();
        if (_stage != VpnStage.Connected || _handle < 0 && _xray is null)
        {
            return;
        }

        // Skips the callbacks of the tunnel's own network, of the same network under it, and of no network at all.
        var key = AndroidNetworks.Read(this).UnderKey;
        if (key is null
            || string.Equals(Interlocked.Exchange(ref _underKey, key), key, StringComparison.Ordinal)
            || key == NetworkSnapshot.NoNetwork)
        {
            return;
        }

        // The network under the tunnel is another one now, so a link that was being repaired is worth one
        // attempt straight away rather than at the end of a wait the old network earned.
        if (_recovery.Repairing)
        {
            _recovery.Reset();
            Reraise("the network under the tunnel changed while the link was being repaired; raising the session again");
            return;
        }

        _recovery.Reset();
        if (_xray is not null)
        {
            Reraise("the network under Xray changed; raising the session again");
            return;
        }

        if (_xhttp is not null || VpnBridge.ReadRequest()?.TransportProxy is not null)
        {
            Reraise("the network under the transport proxy changed; raising the session again");
            return;
        }

        var shape = _shape;
        if (shape is null)
        {
            return;
        }

        // A mobile network has nobody beside the device on it.
        var mobile = MobileSubnets();
        var carved = _carved;
        var joined = new List<string>(LocalSubnets()).FindAll(subnet => !carved.Contains(subnet) && !mobile.Contains(subnet));
        var swallowed = SystemRoutes.Captured(shape.Routes, joined);
        if (swallowed.Count == 0)
        {
            return;
        }

        Recarve(swallowed);
    }

    // Takes the networks the device has joined out of the running tunnel; the session is raised again only where
    // that cannot be done under it.
    private void Recarve(IReadOnlyList<string> joined)
    {
        var sits = $"the device now sits on {string.Join(", ", joined)}, which this tunnel carries";
        lock (_swapGate)
        {
            var shape = _shape;
            var handle = _handle;
            if (shape is null || handle < 0)
            {
                return;
            }

            if (Refit(shape, handle, joined))
            {
                _carved = [.. _carved, .. joined];
                var kept = $"{sits}; it leaves the tunnel on its own and the session stays";
                Report(kept);
                Note("tunnel", kept);
                return;
            }
        }

        Reraise($"{sits}; raising the session again so the network around the device stays reachable");
    }

    // Hands the networks to the engine where it sends the local network out itself, and rebuilds the tun without
    // them otherwise.
    private bool Refit(TunShape shape, int handle, IReadOnlyList<string> joined)
    {
        var around = Spared(joined, Pinned(shape.Servers, _signal));
        if (shape.LocalInside)
        {
            var verdicts = new StringBuilder(_verdicts);
            foreach (var subnet in around)
            {
                verdicts.Append(subnet).Append("=direct\n");
            }

            var spec = new StringBuilder(verdicts.ToString());
            foreach (var address in Refused())
            {
                spec.Append('\n').Append(address).Append("/32=block");
            }

            if (!AwgEngine.SetVerdicts(handle, spec.ToString()))
            {
                return false;
            }

            _verdicts = verdicts.ToString();
            return true;
        }

        var routes = SystemRoutes.Without(shape.Routes, around);
        var next = shape with { Routes = routes };
        if (routes.Count == 0
            || (shape.ProxyPort == 0 && routes.Count > RouteBudget.Max)
            || !Swap(handle, next, _excluded, out _))
        {
            return false;
        }

        _shape = next;
        return true;
    }

    // Raises the running session again, one at a time. What asks for it differs - the device changed networks, or
    // the link stopped carrying - and what it takes does not.
    private bool Reraise(string why)
    {
        if (_stage != VpnStage.Connected || _handle < 0 && _xray is null)
        {
            return false;
        }

        // Leaves the session standing while no network is under it.
        if (AndroidNetworks.Read(this).Under == NetworkSnapshot.NoNetwork)
        {
            return false;
        }

        if (Interlocked.Exchange(ref _reraising, 1) == 1)
        {
            return false;
        }

        var request = VpnBridge.PrepareRequest();
        if (request is null)
        {
            Interlocked.Exchange(ref _reraising, 0);
            return false;
        }

        if (request.TransportProxyFault is { Length: > 0 } fault)
        {
            Interlocked.Exchange(ref _reraising, 0);
            Teardown(VpnStage.Failed, fault, nameof(ConnectFailureReason.TransportRejected));
            return true;
        }

        Report(why);
        Note("tunnel", why);
        _unattended = true;
        if (!PublishAcceptedStage(VpnStage.Connecting, request.SessionId, dropped: true))
        {
            Interlocked.Exchange(ref _reraising, 0);
            return false;
        }
        Dial(VpnBridge.ReadPlan(), request, repair: true, () => Interlocked.Exchange(ref _reraising, 0));

        return true;
    }

    // Dials the session until it stands, fails on a cause another attempt does not get past, or is taken back.
    private void Dial(GeoRoutingPlan plan, VpnRequest request, bool repair, Action? done = null, bool onlyCurrent = false)
    {
        var dial = new CancellationTokenSource();
        var replaced = default(CancellationTokenSource);
        var refused = false;
        lock (_dialGate)
        {
            if ((repair || onlyCurrent) && _dialRequest?.SessionId != request.SessionId)
            {
                refused = true;
            }
            else
            {
                if (_dialRequest is { } accepted && accepted.SessionId == request.SessionId)
                {
                    request = request with { Name = accepted.Name };
                }

                replaced = Interlocked.Exchange(ref _dial, dial);
                var ct = dial.Token;
                var named = TunnelSignal.Of(request.SignalPort, request.SignalFrom ?? [], request.Config, request.Ipv6);
                var signal = named is null ? null : named with { AllowDisconnect = request.AllowSignalDisconnect };
                var pathFailures = 0;
                var failedId = repair && _recovery.Repairing ? _activeVpnId : null;
                var steps = new DialSteps(
                    () => AndroidNetworks.Read(this).Under != NetworkSnapshot.NoNetwork,
                    token => BringUpRequestAsync(plan, request, signal, repair, failedId, token),
                    PauseAsync,
                    () => Tell($"this device is on no network, so {request.Name} is not dialled; it is dialled as soon as one is there"),
                    () => Tell($"a network is there, so {request.Name} is dialled"),
                    (failures, delay, outcome) =>
                    {
                        if (DialPathProbe.IsNetworkFailure(outcome.Reason))
                        {
                            Interlocked.Increment(ref pathFailures);
                        }
                        else
                        {
                            Volatile.Write(ref pathFailures, 0);
                        }

                        Retrying(request.SessionId, failures, delay, outcome, ct);
                    });
                var previous = _dialing;
                _dialRequest = request;
                _dialRepair = repair;
                if (_retryPathIssue != DialPathIssue.None)
                {
                    _retryPathIssue = DialPathIssue.None;
                    Publish(VpnStage.Connecting, request.Name);
                }

                _dialing = Task.Run(() => DialAsync(previous, steps, done, ct, request.SessionId));
                _ = Task.Run(() => WatchDialPathAsync(request, () => Volatile.Read(ref pathFailures), ct));
            }
        }

        if (refused)
        {
            dial.Dispose();
            done?.Invoke();
            return;
        }

        replaced?.Cancel();
    }

    private async Task WatchDialPathAsync(VpnRequest request, Func<int> failures, CancellationToken ct)
    {
        var targets = DialTargets(request);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                lock (_dialGate)
                {
                    if (_dial?.Token != ct || _stage != VpnStage.Connecting)
                    {
                        return;
                    }
                }

                var network = AndroidNetworks.Read(this);
                var issue = network.Under.Length == 0 || network.Under == NetworkSnapshot.NoNetwork
                    ? DialPathIssue.None
                    : await DialPathProbe.CheckAsync(targets, socket => ProtectUnderlaySocket(socket.Handle.ToInt32()), ct,
                        (host, token) => Task.Run(() => ResolvePhysical(host), token)).ConfigureAwait(false);
                if (failures() < DialPathProbe.FailedAttempts ||
                    !string.Equals(network.UnderKey, AndroidNetworks.Read(this).UnderKey, StringComparison.Ordinal))
                {
                    issue = DialPathIssue.None;
                }

                lock (_dialGate)
                {
                    if (ct.IsCancellationRequested || _dial?.Token != ct || _stage != VpnStage.Connecting
                        || _dialRequest is not { } current || current.SessionId != request.SessionId)
                    {
                        return;
                    }

                    if (_retryPathIssue != issue)
                    {
                        _retryPathIssue = issue;
                        Publish(VpnStage.Connecting, current.Name);
                    }
                }

                await Task.Delay(DialPathProbe.CheckInterval, ct).ConfigureAwait(false);
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("GeoVpnService", error, "Checking the dial path failed");
        }
    }

    private static IReadOnlyList<DialProbeTarget> DialTargets(VpnRequest request)
    {
        if (XrayClientProfile.TryEndpoint(request.Config, out var endpoint))
        {
            return [new DialProbeTarget(endpoint.IdnHost, endpoint.Port, true)];
        }

        if (request.ProxyCandidates is { } candidates)
        {
            return [.. candidates.Select(proxy => DialProbeTarget.FromConfig(request.Config, proxy))];
        }

        if (request.TransportProxy is null && request.WsHost is { Length: > 0 } host && request.WsPort > 0)
        {
            var legacy = WsEndpoint.Of(host, request.WsPort, WgConfigEditor.GetEndpoint(request.Config), string.Empty);
            return [new DialProbeTarget(legacy.Host, legacy.Port, true)];
        }

        return [DialProbeTarget.FromConfig(request.Config, request.TransportProxy)];
    }

    private async Task<DialOutcome> BringUpRequestAsync(GeoRoutingPlan plan, VpnRequest request, SignalPlace? signal,
        bool repair, string? failedId, CancellationToken ct)
    {
        _dialNode = null;
        var activePlan = plan.WithServer(request.ServerPlan);
        if (Application is not IVpnAdmission admission)
        {
            return DialOutcome.Failed(ConnectFailureReason.AdmissionUnavailable, nameof(ConnectFailureReason.AdmissionUnavailable));
        }

        if (XrayClientProfile.IsConfig(request.Config))
        {
            try
            {
                var authorized = await admission.AuthorizeAsync(request, OpenAsync, ct).ConfigureAwait(false);
                var xray = XrayClientProfile.Read(authorized);
                if (xray is null)
                {
                    return DialOutcome.Failed(ConnectFailureReason.ConfigInvalid);
                }

                return await BringUpXrayAsync(activePlan, request, xray, ct).ConfigureAwait(false);
            }
            catch (AdmissionException ex)
            {
                return Refused(ex);
            }
        }

        var original = request.Config;

        if (VpnBridge.ReadRequest() is { } current && current.SessionId == request.SessionId && current.Config == request.Config)
        {
            request = request with { Linked = current.Linked, VpnSelection = current.VpnSelection };
        }

        var direct = request.TransportProxy is null && request.ProxyCandidates is null
            && string.IsNullOrEmpty(request.WsHost) && string.IsNullOrEmpty(request.TransportProxyFault);
        var nodes = LinkedVpn.List(direct ? request.Linked : null, request.Config);
        var selection = request.VpnSelection;
        if (nodes.Length < 2 && selection is null)
        {
            _activeVpnId = null;
            if (direct && nodes is [{ Original: true } source])
            {
                _dialNode = new VpnPriorityEntry(source.Id, source.Host, source.Port);
            }

            return await OriginalAsync(ct).ConfigureAwait(false);
        }

        var result = await LinkedVpnDial.RunAsync(nodes, AttemptAsync, ct, failedId, selection, OnFallback).ConfigureAwait(false);
        return _hold.Active && result.Reason == ConnectFailureReason.NoVpnNode
            ? DialOutcome.Failed(ConnectFailureReason.NoHandshake, "No available VPN server")
            : result;

        void OnFallback()
        {
            VpnBridge.ChangeVpnSelection(request.SessionId, selection, null);
        }

        async Task<DialOutcome> AttemptAsync(LinkedVpnNode node, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _dialNode = new VpnPriorityEntry(node.Id, node.Host, node.Port);
            var outcome = node.Original
                ? await OriginalAsync(token).ConfigureAwait(false)
                : await AlternateAsync(node, token).ConfigureAwait(false);
            if (!outcome.Up && IsCurrentSession(request.SessionId))
            {
                Release();
            }

            return outcome;
        }

        async Task<DialOutcome> AlternateAsync(LinkedVpnNode node, CancellationToken token)
        {
            var timeout = !repair && selection?.Id == node.Id ? _manualNodeHelloTimeout : default(TimeSpan?);
            var started = Stopwatch.StartNew();
            var text = await LinkedVpn.ResolveAsync(request.Linked, request.Config, node.Id, token, OpenAsync, timeout)
                .ConfigureAwait(false);
            var result = text is null ? "unavailable" : "confirmed";
            var message = $"Linked VPN profile {result} in {started.ElapsedMilliseconds} ms";
            Report(message);
            if (text is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.UnderlayUnreachable);
            }

            if (OfferedRoutes.Required(text))
            {
                return DialOutcome.Failed(ConnectFailureReason.ServerRoutesUnavailable);
            }

            var transport = new ConfigTransport(request.Name, false) { Ipv6Mode = request.LinkedIpv6 };
            var dns = VpnDns.Pick(request.LinkedDns, null, WgConfigEditor.GetDns(text));
            return await BringUpAsync(plan, text, request.Name, request.AppMode, request.AppList, request.Mtu, request.MtuMode,
                Ipv6Plan.Enabled(transport, text), null, 0, false, request.EngineLog, request.DirectTcp, request.ExcludeRoutes,
                request.BypassApps, request.LocalInTunnel, null, false, token, [.. dns.Servers], dns.Network, null,
                request.SessionId).ConfigureAwait(false);
        }

        async ValueTask<Stream> OpenAsync(System.Net.Http.SocketsHttpConnectionContext context, CancellationToken token)
        {
            foreach (var address in ResolvePhysical(context.DnsEndPoint.Host))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    return await PastTunnelAsync(context, address, token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException)
                {
                    global::Android.Util.Log.Warn("GeoVpnService", "VPN service unreachable", ex);
                }
            }

            throw new IOException("VPN service unreachable");
        }

        static DialOutcome Refused(AdmissionException ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "connection admission denied", ex);
            var reason = ex.Reason.ToString();
            return DialOutcome.Failed(ex.Reason, reason);
        }

        async Task<DialOutcome> OriginalAsync(CancellationToken token)
        {
            if (request.TransportProxyFault is { Length: > 0 } fault)
            {
                return DialOutcome.Failed(ConnectFailureReason.TransportRejected, fault);
            }

            try
            {
                original = await admission.AuthorizeAsync(request, OpenAsync, token).ConfigureAwait(false);
            }
            catch (AdmissionException ex)
            {
                return Refused(ex);
            }

            return request.ProxyCandidates is { } candidates
                ? await ProxyFailover.RunAsync(candidates, RotateAsync, (candidate, outcome) => Tell(
                    $"{request.Name}: proxy {candidate.Record.Reference.Source}/{candidate.Record.Reference.Id} failed with {outcome.Reason}"), token).ConfigureAwait(false)
                : await BringUpSelectedAsync(request.TransportProxy, token).ConfigureAwait(false);
        }

        Task<DialOutcome> BringUpSelectedAsync(ResolvedTransportProxy? candidate, CancellationToken token) =>
            BringUpAsync(activePlan, original, request.Name, request.AppMode, request.AppList, request.Mtu, request.MtuMode,
                request.Ipv6, request.WsHost, request.WsPort, request.WsOffered, request.EngineLog, request.DirectTcp,
                request.ExcludeRoutes, request.BypassApps, request.LocalInTunnel, signal, repair && nodes.Length < 2, token,
                request.VpnDns, request.VpnDnsNetwork, candidate, request.SessionId);

        async Task<DialOutcome> RotateAsync(ResolvedTransportProxy candidate, CancellationToken token)
        {
            var outcome = await BringUpSelectedAsync(candidate, token).ConfigureAwait(false);
            if (!outcome.Up && IsCurrentSession(request.SessionId))
            {
                Release();
            }

            return outcome;
        }
    }

    private (VpnRequest? Request, bool Repair) DialState()
    {
        lock (_dialGate)
        {
            return (_dialRequest, _dialRepair);
        }
    }

    private void RenameSession()
    {
        var rename = VpnBridge.ReadSessionRename();
        if (rename is null)
        {
            return;
        }

        var applied = false;
        try
        {
            lock (_dialGate)
            {
                if (_stage is (VpnStage.Connecting or VpnStage.Connected)
                    && _dialRequest is { } dialing && dialing.SessionId == rename.SessionId
                    && Guid.TryParseExact(rename.RequestId, "N", out _)
                    && VpnBridge.RenameRunningSession(rename))
                {
                    _dialRequest = dialing with { Name = rename.NewName };
                    _session.Rename(rename.OldName, rename.NewName);
                    applied = true;
                }
            }

            if (applied)
            {
                lock (_swapGate)
                {
                    if (IsCurrentSession(rename.SessionId) && _shape?.Name == rename.OldName)
                    {
                        _shape = _shape with { Name = rename.NewName };
                    }
                }

                lock (_noticeGate)
                {
                    _noticeName = rename.NewName;
                    _noticeText = string.Empty;
                }

                KeepMarks();
                PublishAcceptedStage(_stage, rename.SessionId);
            }
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("GeoVpnService", error, "renaming the accepted session failed");
            applied = false;
        }

        VpnBridge.WriteSessionRenameAck(rename, applied);
    }

    private bool IsCurrentSession(string sessionId)
    {
        lock (_dialGate)
        {
            return sessionId.Length > 0 && _dialRequest?.SessionId == sessionId;
        }
    }

    private bool PublishAcceptedStage(VpnStage stage, string sessionId, bool dropped = false)
    {
        lock (_dialGate)
        {
            if (_dialRequest is not { } request || request.SessionId != sessionId
                || stage is not (VpnStage.Connecting or VpnStage.Connected))
            {
                return false;
            }

            if (dropped)
            {
                _session.Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                KeepMarks();
            }

            Publish(stage, request.Name);
            return true;
        }
    }

    private string? PublishAcceptedTransport(string sessionId, RunningTransportProxy transport)
    {
        lock (_dialGate)
        {
            if (_dialRequest is not { } request || request.SessionId != sessionId)
            {
                return null;
            }

            VpnBridge.WriteRunningTransport(sessionId, request.Name, transport);
            return request.Name;
        }
    }

    private bool CompleteAcceptedSession(string sessionId)
    {
        lock (_dialGate)
        {
            if (_dialRequest is not { } request || request.SessionId != sessionId)
            {
                return false;
            }

            _session.Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), request.Name);
            _hold.Raised();
            _ = KeepBasesAsync();
            KeepMarks();
            if (_preparation?.Session == request.SessionId)
            {
                _preparation = null;
            }

            _activeVpnId = _dialNode?.Id;
            if (_dialNode is { } connected)
            {
                VpnBridge.SetRunningVpnNode(sessionId, connected);
            }

            var fallback = !_dialRepair && request.VpnSelection is { } selected && selected.Id != _activeVpnId;
            var reason = fallback ? VpnBridge.NodeFallback : null;
            Publish(VpnStage.Connected, request.Name, reason);
            return true;
        }
    }

    private void RefreshTransport()
    {
        if (_stage is not (VpnStage.Connecting or VpnStage.Connected))
        {
            return;
        }

        var state = DialState();
        var request = _stage == VpnStage.Connecting ? VpnBridge.PrepareRequest() : VpnBridge.ReadRequest();
        if (request is null)
        {
            Teardown(VpnStage.Disconnected, null);
            return;
        }

        var dialing = state.Request;
        if (dialing is null || dialing.ProxyCandidates is not null || !TransportProxyRefresh.ChangesDial(_stage == VpnStage.Connecting,
            dialing.SessionId, dialing.Name, dialing.TransportProxy, dialing.TransportProxyFault,
            request.SessionId, request.Name, request.TransportProxy, request.TransportProxyFault,
            TransportProxyRefresh.LegacyFront(dialing.WsHost, dialing.WsPort, dialing.WsOffered),
            TransportProxyRefresh.LegacyFront(request.WsHost, request.WsPort, request.WsOffered)))
        {
            return;
        }

        if (request.TransportProxyFault is { Length: > 0 } fault)
        {
            Teardown(VpnStage.Failed, fault, nameof(ConnectFailureReason.TransportRejected));
            return;
        }

        var why = "the server proxy changed while the session was connecting; dialling it again";
        Report(why);
        Note("tunnel", why);
        Dial(VpnBridge.ReadPlan(), request, state.Repair, () => Interlocked.Exchange(ref _reraising, 0));
    }

    // Runs a dial once the one before it has ended, and ends the session on a cause no attempt gets past.
    private async Task DialAsync(Task previous, DialSteps steps, Action? done, CancellationToken ct, string sessionId)
    {
        try
        {
            await previous.ConfigureAwait(false);
            var end = await ConnectRetry.RunAsync(steps, ct).ConfigureAwait(false);
            if (end is null)
            {
                Release();
            }
            else if (!end.Value.Up && !ct.IsCancellationRequested)
            {
                Teardown(VpnStage.Failed, end.Value.Detail, end.Value.Reason.ToString(), sessionId);
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("GeoVpnService", "the dial failed: " + ex);
            if (!ct.IsCancellationRequested)
            {
                Teardown(VpnStage.Failed, ex.Message, nameof(ConnectFailureReason.Unknown), sessionId);
            }
        }
        finally
        {
            done?.Invoke();
        }
    }

    // Takes down what the failed attempt left and tells the head the dial goes on.
    private void Retrying(string sessionId, int failures, TimeSpan delay, DialOutcome outcome, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || !IsCurrentSession(sessionId))
        {
            return;
        }

        var held = _hold.Active;
        if (!held)
        {
            Release();
            Unhold();
        }

        _retry = failures;
        if (!PublishAcceptedStage(VpnStage.Connecting, sessionId))
        {
            return;
        }

        var name = DialState().Request?.Name ?? string.Empty;
        var cause = outcome.Detail.Length > 0 ? outcome.Detail : outcome.Reason.ToString();
        var when = delay > TimeSpan.Zero ? $"in {(int)delay.TotalSeconds} s" : "at once";
        Tell($"could not reach the server of {name}: {cause}; trying again {when}, attempt {failures + 1}"
            + (held ? "; the leak guard keeps the tun up meanwhile, so what it carries does not leave directly" : string.Empty));
    }

    // Waits the time out; a network under the device other than the one the wait began on ends it sooner.
    private async Task PauseAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        using (var wake = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            _wakeKey = AndroidNetworks.Read(this).UnderKey;
            _wake = wake;
            try
            {
                await Task.Delay(delay, wake.Token).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
            }
            finally
            {
                _wake = null;
            }
        }
    }

    // Ends the pause of the dial once the network under the device is another one.
    private void WakeDial()
    {
        var wake = _wake;
        if (wake is null)
        {
            return;
        }

        var key = AndroidNetworks.Read(this).UnderKey;
        if (key is null || string.Equals(key, _wakeKey, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            wake.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Writes a line of the dial to the routing log and to the journal.
    private static void Tell(string text)
    {
        Report(text);
        Note("tunnel", text);
    }

    /// <summary>
    /// Callback handing every change of the network under the tunnel to a delegate.
    /// </summary>
    private sealed class UnderlayWatch : ConnectivityManager.NetworkCallback
    {
        /// <summary>
        /// Called on each change.
        /// </summary>
        public Action? Changed { get; set; }

        /// <inheritdoc/>
        public override void OnAvailable(Network network) => Changed?.Invoke();

        /// <inheritdoc/>
        public override void OnLost(Network network) => Changed?.Invoke();

        /// <inheritdoc/>
        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties) => Changed?.Invoke();
    }

    /// <summary>
    /// Callback telling the looks what the system says of every network of the device.
    /// </summary>
    private sealed class NetworkWatch : ConnectivityManager.NetworkCallback
    {
        /// <summary>
        /// The looks that are told.
        /// </summary>
        public NetworkLooks? Looks { get; set; }

        /// <inheritdoc/>
        public override void OnAvailable(Network network) => Looks?.Changed();

        /// <inheritdoc/>
        public override void OnLost(Network network) => Looks?.Gone(network.NetworkHandle);

        /// <inheritdoc/>
        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities networkCapabilities)
        {
            Looks?.Noted(network.NetworkHandle, false, AndroidNetworks.Mark(networkCapabilities));
        }

        /// <inheritdoc/>
        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties)
        {
            Looks?.Noted(network.NetworkHandle, true, AndroidNetworks.Mark(network, linkProperties));
        }
    }

    // Raises the session once and tells what the attempt ended with.
    private async Task<DialOutcome> BringUpAsync(GeoRoutingPlan plan, string config, string name, string? appMode, string[]? appList, int mtu, int mtuMode, bool ipv6, string? wsHost, int wsPort, bool wsOffered, int engineLog, bool directTcp, bool excludeRoutes, string[]? bypassApps, bool localInTunnel, SignalPlace? signal, bool repair, CancellationToken ct, string[]? vpnDns = null, bool vpnDnsNetwork = false, ResolvedTransportProxy? transportProxy = null, string sessionId = "")
    {
        try
        {
            // A connect on top of a live session takes the old one down first, or its relay and its sockets stay behind.
            if (ct.IsCancellationRequested || !IsCurrentSession(sessionId))
            {
                return DialOutcome.Failed(ConnectFailureReason.Unknown);
            }

            var startup = Stopwatch.StartNew();
            Release();
            Past(true);
            var acceptedName = PublishAcceptedTransport(sessionId, RunningTransportProxy.From(transportProxy, config));
            if (acceptedName is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.Unknown);
            }

            name = acceptedName;
            // Makes the peer answer on its own, so a quiet link is neither dropped by the provider nor mistaken
            // for a live one.
            var resolved = transportProxy is null && (string.IsNullOrEmpty(wsHost) || wsPort <= 0)
                ? ResolveEndpoint(config, engineLog, ct).Config
                : WgConfigEditor.EnsurePersistentKeepalive(config, KeepaliveSeconds);
            if (resolved is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.NoHandshake, "no handshake on any endpoint address");
            }
            // The size is read off the link to the server, which the carrier is about to hide behind the loopback.
            var underlay = resolved;
            var configuredDns = vpnDns is { Length: > 0 } picked ? picked : WgConfigEditor.GetDns(resolved);
            var servers = vpnDnsNetwork ? [] : PreparationProfile.DnsServers(configuredDns);
            // The name servers of the network under the tunnel leave the tun with the network the device sits on.
            IReadOnlyList<string> networkDns = vpnDnsNetwork
                ? [.. (AndroidNetworks.Read(this).UnderDns ?? []).Select(server => server + "/32")]
                : [];
            if (vpnDnsNetwork)
            {
                Report("the names through the tunnel are left to the network of this device: the tunnel names no DNS of its own");
            }

            var serverRoutes = plan.ServerPlan is { UseRoutes: true };
            var pinned = Pinned(servers, signal);
            var source = PreparedSource(sessionId);
            if (source is not null || serverRoutes)
            {
                excludeRoutes = false;
            }

            if (serverRoutes)
            {
                pinned = pinned.Union(plan.ServerPlan!.Pools).ToArray();
                ipv6 &= plan.ProxyRoutes.Any(IsIpv6);
            }

            var relay = CreateRelay(plan, resolved, pinned);
            _proxyPort = relay?.Start() ?? 0;
            _relay = relay;
            // Live tun replacement from Android 13.
            _liveTun = excludeRoutes && Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu;
            _signal = signal;
            IReadOnlyList<string> hot = excludeRoutes
                ? [.. HotDirect().Where(address => !pinned.Contains(address + "/32", StringComparer.Ordinal))]
                : [];
            // The network the device sits on stays inside the tun only where the engine sends it out itself.
            var carveLocal = serverRoutes || !localInTunnel || _localCarveForced || !(directTcp || _proxyPort > 0);
            // The names the route table holds are asked of the name servers of the tunnel once it carries; until
            // then the tun stands on the addresses they came back with last time.
            var heldNames = HeldNames(plan);
            var knownNames = heldNames > 0 ? KnownNames(plan) : null;
            var cachedNames = knownNames is { Count: > 0 }
                && plan.DirectDomains.Count == 0 && plan.BlockDomains.Count == 0;
            var late = heldNames > 0 && (!vpnDnsNetwork || cachedNames);
            var rules = await MaterializeAsync(plan, resolved, servers, _proxyPort > 0, hot, !_liveTun, carveLocal, pinned, !late, networkDns,
                late ? knownNames : null, ct).ConfigureAwait(false);
            if (!late && rules.Answers is { } answers)
            {
                KeepNames(plan, answers);
            }

            Report($"VPN startup routing ready at {startup.ElapsedMilliseconds} ms");
            _routed = relay is null ? RoutedReport(plan, rules) : null;
            if (_proxyPort == 0 && rules.Tunneled.Count > RouteBudget.Max)
            {
                Report($"{rules.Tunneled.Count} routes are more than the {RouteBudget.Max} this android takes in one "
                    + "transaction; shorten the routing list");
                return DialOutcome.Failed(ConnectFailureReason.TooManyRoutes, $"{rules.Tunneled.Count} of {RouteBudget.Max}");
            }

            // A dial taken back by now builds no tun.
            if (ct.IsCancellationRequested)
            {
                return DialOutcome.Failed(ConnectFailureReason.Unknown);
            }

            var carrier = await StartCarrierAsync(config, wsHost, wsPort, wsOffered, engineLog, ct, name, transportProxy, sessionId).ConfigureAwait(false);
            if (carrier is not null)
            {
                _carrier = carrier.WebSocket;
                _xhttp = carrier.XHttp;
                resolved = WgConfigEditor.SetEndpoint(resolved, $"{ProxyHost}:{carrier.LocalPort}");
            }
            else
            {
                _reach = (DialledAddress(underlay), ConfigServices.Target(config)?.Port ?? 0);
            }

            Report($"VPN startup carrier prepared at {startup.ElapsedMilliseconds} ms");
            if (plan.ServerPlan is not null)
            {
                var allowed = !serverRoutes && ipv6 ? rules.Tunneled.Append("::/0").ToArray() : rules.Tunneled;
                resolved = WgConfigEditor.ApplyAllowedIps(resolved, allowed);
            }

            var uapi = WgQuickToUapi.Convert(resolved);
            if (uapi is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.ConfigInvalid, "invalid config");
            }

            // The mode says where the size comes from: the link, the config text, or the one stored for it.
            var size = MtuPlan.ResolveForLink(MtuModes.From(mtuMode), mtu, underlay, carrier is not null, ipv6);
            Report($"packets leave at {size} bytes ({MtuModes.Text(MtuModes.From(mtuMode))})");
            var excluded = _liveTun ? rules.Carried : [];
            Past(false);
            var pfd = TunFor(resolved, name, appMode, appList, bypassApps, size, ipv6, rules.Tunneled, servers,
                _proxyPort, rules.Direct, rules.Blocked, source, ref excluded, out var parts, out var prepared, out var establishError);
            if (pfd is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.TunnelSetupFailed, establishError ?? "establish failed");
            }

            var outside = prepared ? SystemRoutes.Without(["0.0.0.0/0"], rules.Tunneled) : [];
            var directOutside = outside.Count > 0;
            if (directOutside)
            {
                var verdicts = Verdicts([], outside, []);
                rules = rules with { Verdicts = rules.Verdicts + verdicts };
            }

            Keep(pfd, parts, prepared);

            // What this tun leaves outside itself, held for as long as it lives: its route list is fixed now and the
            // networks under it are not.
            _carved = new List<string>(rules.Local);
            lock (_dialGate)
            {
                if (_dialRequest is not { } accepted || accepted.SessionId != sessionId)
                {
                    return DialOutcome.Failed(ConnectFailureReason.Unknown);
                }

                name = accepted.Name;
                _shape = new TunShape(resolved, name, appMode, appList, bypassApps, size, ipv6, rules.Tunneled, servers,
                    _proxyPort, !carveLocal);
            }
            _excluded = excluded;

            var tunFd = pfd.DetachFd();
            var handle = AwgEngine.TurnOn(Restrict(uapi, rules.Allowed), tunFd, engineLog, Protect);
            if (handle < 0)
            {
                ParcelFileDescriptor.AdoptFd(tunFd)?.Close();
                return DialOutcome.Failed(ConnectFailureReason.EngineStartFailed, "engine start failed");
            }

            Report($"VPN startup engine started at {startup.ElapsedMilliseconds} ms");
            _handle = handle;
            _verdicts = rules.Verdicts;
            var decided = rules.Verdicts.Length > 0 && AwgEngine.SetVerdicts(handle, rules.Verdicts);
            if (decided)
            {
                Report($"{plan.BlockRoutes.Count} blocked and {plan.DirectRoutes.Count} direct range(s) handed to "
                    + "the engine, which decides them on the packet");
            }

            // What the previous session used: the engine takes these addresses back before the first packet, so a
            // reconnect and a restart find them decided instead of unknown. The role is the one the rules name
            // now, and an address they do not name stays behind.
            var cache = serverRoutes ? string.Empty : LiveCache();
            var preloaded = serverRoutes ? 0 : AwgEngine.PreloadLive(handle, cache);
            if (preloaded > 0)
            {
                Report($"{preloaded} address(es) used before this session are decided from the start");
            }

            var streams = (directOutside || directTcp || _proxyPort > 0) && AwgEngine.SetTcpDirect(handle, true);
            if (directOutside && (!decided || !streams))
            {
                return DialOutcome.Failed(ConnectFailureReason.EngineStartFailed, "direct routing unavailable");
            }
            if (streams)
            {
                Report("a stream to a direct range leaves on a protected socket as well, so the relay is no longer "
                    + "the only way past the tunnel");
            }

            // A local network inside the tun rides the tunnel unless the engine sends it out itself.
            if (!carveLocal && !(decided && streams))
            {
                Report("the engine decides no destination on the packet here, so the network the device sits on "
                    + "leaves the tun again");
                _localCarveForced = true;
                return await BringUpAsync(plan, config, name, appMode, appList, mtu, mtuMode, ipv6, wsHost, wsPort, wsOffered,
                    engineLog, directTcp, excludeRoutes, bypassApps, localInTunnel, signal, repair, ct, vpnDns, vpnDnsNetwork, transportProxy, sessionId).ConfigureAwait(false);
            }

            // All UDP on the tunnel leaves no datagram to the owner check.
            if (_proxyPort > 0 && AwgEngine.SetRelay(handle, _proxyPort, !plan.FullTunnel && !plan.AllUdp, Owner))
            {
                Report("streams are taken off the tun and decided in the relay, so the applications are offered no "
                    + "proxy and see none");
            }

            // Passes the idle window to the engine.
            _ttlSeconds = plan.TtlSeconds;
            AwgEngine.SetVerdictTtl(handle, plan.TtlSeconds);
            VpnBridge.WriteRouteTtl(plan.TtlSeconds);

            // The peer has to answer before the session counts as up: the tun and the engine start over a dead
            // server just as well, and the head would paint a live connection over nothing.
            var handshake = await WaitForHandshakeAsync(handle, repair, ct).ConfigureAwait(false);
            if (handshake <= 0)
            {
                return DialOutcome.Failed(ConnectFailureReason.NoHandshake, "no handshake");
            }

            Report($"VPN startup WG handshake received at {startup.ElapsedMilliseconds} ms");
            if (_reach.Server is { } answered)
            {
                var host = transportProxy?.Record?.Proxy?.Host
                    ?? (wsPort > 0 && !string.IsNullOrEmpty(wsHost)
                        ? WsEndpoint.Of(wsHost, wsPort, WgConfigEditor.GetEndpoint(config), string.Empty).Host
                        : ConfigServices.Host(config));
                _answeredHosts[HostKey(host)] = answered;
            }

            var keepalive = new CancellationTokenSource();
            _keepalive = keepalive;
            // What the tunnel loses: the peer counters keep no trace of a packet that never arrived, so the far
            // end is echoed every few seconds - the peer where the server gives it an address, and otherwise the
            // resolvers, which the tunnel carries even where it carries nothing else of that subnet.
            var targets = LinkLossProbe.Targets(WgConfigEditor.GetAddresses(resolved), servers);
            var echo = new TunnelEcho(this, WgConfigEditor.GetAddresses(resolved), Report);
            var loss = new LinkLossProbe(targets, echo: echo.RoundTripAsync);
            _loss = loss;
            _ = Task.Run(() => loss.RunAsync(keepalive.Token));

            // The handshake proves the channel, not the path to it: the system takes a fresh network into use a
            // while after establish() returns, and until then the applications go beside the tunnel. The stage
            // waits for the first byte that came back through it.
            IReadOnlyList<System.Net.IPAddress> echoed = [.. targets.Select(System.Net.IPAddress.Parse)];
            var carried = await WaitForTrafficAsync(loss, () => echo.Reaches(echoed), handle, ct).ConfigureAwait(false);
            Report($"VPN startup traffic checked at {startup.ElapsedMilliseconds} ms");
            if (_handle != handle || ct.IsCancellationRequested)
            {
                return DialOutcome.Raised;
            }

            Report(carried switch
            {
                true => "the tunnel carries traffic both ways",
                false => $"the peer answered, but nothing has come back through the tun in {TrafficWaitSeconds} s; the "
                    + "session is reported as up on the handshake alone",
                null => "the peer answered, and the tun takes in none of the addresses an echo would prove it by; the "
                    + "session is reported as up on the handshake alone",
            });
            if (late && !cachedNames && await SettleNamesAsync(plan, resolved, servers, hot, carveLocal, pinned, handle, ct, networkDns).ConfigureAwait(false) is { } settled)
            {
                return settled;
            }

            _underKey = AndroidNetworks.Read(this).UnderKey;
            if (!CompleteAcceptedSession(sessionId))
            {
                return DialOutcome.Failed(ConnectFailureReason.Unknown);
            }
            PublishLink(handshake, LinkReading.Empty);
            var rekey = WgConfigEditor.GetRekeyAfterSeconds(resolved);
            _rekeySeconds = rekey;
            _ = Task.Run(() => ReportLinkAsync(loss, LinkHealth.ChurnPerMinuteFor(rekey), keepalive.Token));
            if (signal is not null)
            {
                var session = keepalive.Token;
                _ = Task.Run(() => ServerSignal.ListenAsync(signal, () => AskedDown(session), SignalNote, session,
                    () =>
                    {
                        if (!session.IsCancellationRequested)
                        {
                            VpnBridge.PublishRoutingChanged(this, name);
                        }

                        return Task.CompletedTask;
                    }));
            }

            if (relay is not null && _proxyPort > 0)
            {
                Report($"streams are decided on {ProxyHost}:{_proxyPort}, which no application is told about, "
                    + $"route ttl {plan.TtlSeconds} s");
            }

            var reports = new CancellationTokenSource();
            _reports = reports;
            _ = Task.Run(() => ReportShareAsync(relay, reports.Token));
            if (_liveTun && _hold.Guard)
            {
                Report("the leak guard keeps this tun in its place, so a destination decided direct leaves through "
                    + "the shim and gets its exclusion at the next connect");
            }
            else if (_liveTun)
            {
                Report("a destination decided direct leaves this tun on its own exclusion, and comes back to it "
                    + "when the cache releases it");
                _ = Task.Run(() => RefreshTunAsync(handle, reports.Token));
            }

            // The port the user set up: it opens with the tunnel, because everything it carries leaves through it.
            var outbound = (IProxyOutbound?)relay ?? new DirectProxyOutbound();
            StartProxy(outbound);
            if (late && cachedNames)
            {
                var refreshToken = reports.Token;
                _ = Task.Run(() => RefreshNamesAsync(plan, resolved, servers, hot, carveLocal, pinned, handle,
                    sessionId, networkDns, refreshToken));
            }

            return DialOutcome.Raised;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Error("GeoVpnService", "bring-up failed: " + ex);
            return DialOutcome.Failed(ReasonFor(ex), NetworkFailure.Describe(ex) ?? ex.Message);
        }
        finally
        {
            Past(false);
        }
    }

    // Asks the name servers of the tunnel for the names the route table holds, puts the tun around their addresses
    // and keeps them for the next connect.
    private async Task<DialOutcome?> SettleNamesAsync(GeoRoutingPlan plan, string config, IReadOnlyList<string> servers, IReadOnlyList<string> hot, bool carveLocal, IReadOnlyList<string> pinned, int handle, CancellationToken ct, IReadOnlyList<string>? networkDns = null, bool keepEmpty = false)
    {
        var rules = await MaterializeAsync(plan, config, servers, _proxyPort > 0, hot, !_liveTun, carveLocal, pinned,
            networkDns: networkDns, ct: ct).ConfigureAwait(false);
        if (_handle != handle || ct.IsCancellationRequested)
        {
            return DialOutcome.Raised;
        }

        lock (_releaseGate)
        {
            if (_handle != handle || ct.IsCancellationRequested)
            {
                return DialOutcome.Raised;
            }

            if (keepEmpty && rules.Answers is { Count: 0 } && KnownNames(plan) is { Count: > 0 })
            {
                Report("the name lookup returned no addresses; the tunnel keeps its previous answers");
                return null;
            }

            if (rules.Answers is { } answers)
            {
                KeepNames(plan, answers);
            }

            if (rules.Tunneled.Count > RouteBudget.Max)
            {
                Report($"{rules.Tunneled.Count} routes are more than the {RouteBudget.Max} this android takes in one "
                    + "transaction; shorten the routing list");
                return DialOutcome.Failed(ConnectFailureReason.TooManyRoutes, $"{rules.Tunneled.Count} of {RouteBudget.Max}");
            }

            lock (_swapGate)
            {
                if (_handle != handle || ct.IsCancellationRequested)
                {
                    return DialOutcome.Raised;
                }

                if (_shape is not { } shape)
                {
                    return DialOutcome.Raised;
                }

                if (!shape.Routes.SequenceEqual(rules.Tunneled, StringComparer.Ordinal))
                {
                    var next = shape with { Routes = rules.Tunneled };
                    if (!Swap(handle, next, _excluded, out var error))
                    {
                        return DialOutcome.Failed(ConnectFailureReason.TunnelSetupFailed, error ?? "the tun could not be rebuilt");
                    }

                    _shape = next;
                    Report($"the tun is rebuilt around the names of the list: {rules.Tunneled.Count} route(s) into the tunnel");
                }

                var spec = new StringBuilder(rules.Verdicts);
                foreach (var address in Refused())
                {
                    spec.Append('\n').Append(address).Append("/32=block");
                }

                if (spec.Length > 0 && AwgEngine.SetVerdicts(handle, spec.ToString()))
                {
                    _verdicts = rules.Verdicts;
                }

                if (_proxyPort == 0)
                {
                    _routed = RoutedReport(plan, rules);
                }
            }
        }

        return null;
    }

    private async Task RefreshNamesAsync(GeoRoutingPlan plan, string config, IReadOnlyList<string> servers,
        IReadOnlyList<string> hot, bool carveLocal, IReadOnlyList<string> pinned, int handle, string sessionId,
        IReadOnlyList<string> networkDns, CancellationToken ct)
    {
        try
        {
            var settled = await SettleNamesAsync(plan, config, servers, hot, carveLocal, pinned, handle, ct, networkDns, keepEmpty: true).ConfigureAwait(false);
            if (settled is { Up: false } && !ct.IsCancellationRequested && _handle == handle && IsCurrentSession(sessionId))
            {
                var state = DialState();
                if (state.Request is { } request && request.SessionId == sessionId)
                {
                    Report("the refreshed names need a new tun; the session is dialled again");
                    Dial(plan, request, repair: true, onlyCurrent: true);
                }
            }
        }
        catch (System.OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Debug("GeoVpnService", error, "refreshing the session names was cancelled");
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("GeoVpnService", error, "refreshing the session names failed");
        }
    }

    // How many names the route table holds.
    private static int HeldNames(GeoRoutingPlan plan) =>
        plan.Held(plan.ProxyDomains).Count + plan.Held(plan.DirectDomains).Count + plan.Held(plan.BlockDomains).Count;

    // The key the answers of the names the route table holds are kept under.
    private static string NamesKey(GeoRoutingPlan plan)
    {
        return NameCache.Key(Named(plan.Held(plan.ProxyDomains)), Named(plan.Held(plan.DirectDomains)), Named(plan.Held(plan.BlockDomains)));

        static IEnumerable<string> Named(IReadOnlyList<GeoDomain> names) => names.Select(name => name.Kind + ":" + name.Value);
    }

    // The addresses the names the route table holds came back with at the last connect of the same names.
    private NameAnswers? KnownNames(GeoRoutingPlan plan)
    {
        try
        {
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, NamesFile);
            return System.IO.File.Exists(path) ? NameCache.Read(System.IO.File.ReadAllText(path), NamesKey(plan)) : null;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading the answers of the names failed: " + ex);
            return null;
        }
    }

    // Keeps the addresses the names the route table holds came back with for the next connect of the same names.
    private void KeepNames(GeoRoutingPlan plan, NameAnswers answers)
    {
        try
        {
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, NamesFile);
            System.IO.File.WriteAllText(path, NameCache.Format(NamesKey(plan), answers));
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "keeping the answers of the names failed: " + ex);
        }
    }

    // Hands out the tun the leak guard holds when the session needs the same one or one that differs in the
    // addresses it leaves out alone, all of them still direct under the list, and builds another otherwise.
    private ParcelFileDescriptor? TunFor(
        string config,
        string name,
        string? appMode,
        string[]? appList,
        string[]? bypassApps,
        int mtu,
        bool ipv6,
        IReadOnlyList<string> routes,
        IReadOnlyList<string> servers,
        int proxyPort,
        IReadOnlyList<string> direct,
        IReadOnlyList<string> blocked,
        IBinder? source,
        ref IReadOnlyList<string> excluded,
        out string parts,
        out bool prepared,
        out string? error)
    {
        parts = Parts(config, name, appMode, appList, bypassApps, mtu, ipv6, routes, servers, proxyPort, excluded);
        error = null;
        if (source is not null)
        {
            var descriptor = PreparedTunnel.Receive(source);
            prepared = descriptor is not null;
            return descriptor;
        }

        if (Held(parts, out prepared) is { } same)
        {
            return same;
        }

        var bare = Parts(config, name, appMode, appList, bypassApps, mtu, ipv6, routes, servers, proxyPort, []);
        if (HeldAround(bare, out var held, out var left) is { } kept)
        {
            if (SystemRoutes.Direct(left, direct, blocked).Count == left.Count)
            {
                Report($"the session rises on the tun the leak guard kept, which leaves {left.Count} address(es) out; the "
                    + $"{excluded.Count} decided direct by now get their exclusion at the next connect");
                parts = held;
                excluded = left;
                return kept;
            }

            Close(kept);
            Report("the tun the leak guard kept leaves out address(es) this list does not send direct, so the session "
                + "rises on another");
        }

        var addresses = WgConfigEditor.GetAddresses(config);
        return BuildTunnel(addresses, name, appMode, appList, bypassApps, mtu, ipv6, routes, servers, excluded, out error);
    }

    // Names the parts a tun is built from.
    private static string Parts(
        string config,
        string name,
        string? appMode,
        string[]? appList,
        string[]? bypassApps,
        int mtu,
        bool ipv6,
        IReadOnlyList<string> routes,
        IReadOnlyList<string> servers,
        int proxyPort,
        IReadOnlyList<string> excluded)
    {
        return string.Join('\n', name, appMode, string.Join(',', appList ?? []), string.Join(',', bypassApps ?? []), mtu, ipv6,
            proxyPort > 0, string.Join(',', WgConfigEditor.GetAddresses(config)), string.Join(',', routes),
            string.Join(',', servers), string.Join(',', excluded.OrderBy(address => address, StringComparer.Ordinal)));
    }

    // Takes a second descriptor of a fresh tun while the traffic is held, and closes the one held before it.
    private void Keep(ParcelFileDescriptor tun, string parts, bool prepared = false)
    {
        var retained = _hold.Guard ? Second(tun) : null;
        Hold(retained, parts, prepared);
    }

    // Closes the tun held with no engine behind it.
    private void Unhold()
    {
        Hold(null, string.Empty);
    }

    // Puts a tun in the place of the one held, and closes that one.
    private void Hold(ParcelFileDescriptor? tun, string parts, bool prepared = false)
    {
        var before = default(ParcelFileDescriptor);
        lock (_heldGate)
        {
            before = _heldTun;
            _heldTun = tun;
            _heldParts = tun is null ? string.Empty : parts;
            _heldPrepared = tun is not null && prepared;
        }

        Close(before);
    }

    // Another descriptor of the tun the leak guard holds, when that tun was built from the same parts.
    private ParcelFileDescriptor? Held(string parts, out bool prepared)
    {
        prepared = false;
        if (!_hold.Active)
        {
            return null;
        }

        var again = default(ParcelFileDescriptor);
        lock (_heldGate)
        {
            if (_heldTun is null || !string.Equals(parts, _heldParts, StringComparison.Ordinal))
            {
                return null;
            }

            again = Second(_heldTun);
            prepared = again is not null && _heldPrepared;
        }

        if (again is not null)
        {
            Report("the session rises on the tun the leak guard kept, so the system puts no other in its place and "
                + "nothing leaves beside it meanwhile");
        }

        return again;
    }

    // Another descriptor of the tun the leak guard holds, when that tun differs from the parts given in the
    // addresses it leaves out alone.
    private ParcelFileDescriptor? HeldAround(string bare, out string parts, out IReadOnlyList<string> excluded)
    {
        parts = string.Empty;
        excluded = [];
        if (!_hold.Active)
        {
            return null;
        }

        lock (_heldGate)
        {
            if (_heldTun is null || _heldPrepared || !_heldParts.StartsWith(bare, StringComparison.Ordinal))
            {
                return null;
            }

            parts = _heldParts;
            excluded = _heldParts[bare.Length..].Split(',', StringSplitOptions.RemoveEmptyEntries);
            return Second(_heldTun);
        }
    }

    private static ParcelFileDescriptor? Second(ParcelFileDescriptor tun)
    {
        try
        {
            return tun.Dup();
        }
        catch (Java.IO.IOException ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "the tun could not be held: " + ex);
            return null;
        }
    }

    private static void Close(ParcelFileDescriptor? tun)
    {
        try
        {
            tun?.Close();
        }
        catch (Java.IO.IOException ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "closing the held tun failed: " + ex);
        }
    }

    // Sends the lookups and the sockets of this process past a tun that stands held with no engine behind it,
    // and back into the tunnel once the dial has what it needs.
    private void Past(bool on)
    {
        if (on == _boundPast || (on && _heldTun is null))
        {
            return;
        }

        try
        {
            var manager = (ConnectivityManager?)GetSystemService(ConnectivityService);
            var under = on ? AndroidNetworks.Under(this) : null;
            if (manager is null || (on && under is null))
            {
                return;
            }

            if (manager.BindProcessToNetwork(under))
            {
                _boundPast = on;
            }
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "binding the process to the network under the tun failed: " + ex);
        }
    }

    // Меряет серверы карточек, оставленные головой. Сокет от туннеля освобождает только этот процесс, поэтому
    // замер отдают сюда, а не пробуют там.
    private void RunCards(Intent intent)
    {
        var id = intent.GetStringExtra(VpnBridge.ExtraCommandId);
        var request = VpnBridge.ReadCommand<CardsRequest>(id);
        if (request is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var payload = await CardProbe
                    .RunAsync(request.Servers, request.CarriesDefault, socket => Protect(socket.Handle.ToInt32()), CancellationToken.None)
                    .ConfigureAwait(false);
                VpnBridge.WriteCommandResult(id!, payload);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("GeoVpnService", "the card probe failed: " + ex);
                var payload = CardProbe.Path(bypassed: false, request.CarriesDefault);
                VpnBridge.WriteCommandResult(id!, payload);
            }
        });
    }

    // Asks the server of the configuration the head wants to move to. The session that stands is left alone: the
    // engine that asks carries nothing, and only this process dials past the tunnel.
    private void RunSwitch(Intent intent)
    {
        var id = intent.GetStringExtra(VpnBridge.ExtraCommandId);
        var request = VpnBridge.ReadCommand<SwitchRequest>(id);
        if (request is null)
        {
            return;
        }

        var standing = _detail ?? string.Empty;
        _ = Task.Run(async () =>
        {
            var verdict = await AskedAsync(request).ConfigureAwait(false);
            if (verdict == SwitchVerdict.Answered)
            {
                Report($"the server of {request.Name} answered, so the tunnel leaves {standing} for it");
            }
            else
            {
                Tell(verdict == SwitchVerdict.Silent
                    ? $"the server of {request.Name} did not answer, so the tunnel stays on {standing}"
                    : $"the server of {request.Name} could not be asked before the tunnel leaves {standing}");
            }

            VpnBridge.WriteCommandResult(id!, verdict);
        });
    }

    // What the server of a configuration said to a handshake.
    private async Task<string> AskedAsync(SwitchRequest request)
    {
        using var budget = new CancellationTokenSource(SwitchBudgetMs);
        try
        {
            var ct = budget.Token;
            var answer = Task.Run(() => AnswersAsync(request, ct), ct);
            return SwitchVerdict.Of(await answer.WaitAsync(ct).ConfigureAwait(false));
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("GeoVpnService", error, "asking the server before the switch failed");
            return SwitchVerdict.Unknown;
        }
    }

    // Whether the server of a configuration answers a handshake; null when it could not be asked.
    private async Task<bool?> AnswersAsync(SwitchRequest request, CancellationToken ct)
    {
        if (_shape is { Config: var running }
            && WgConfigEditor.GetPrivateKey(running) is { } key && key == WgConfigEditor.GetPrivateKey(request.Config)
            && WgConfigEditor.GetPeerPublicKey(running) == WgConfigEditor.GetPeerPublicKey(request.Config))
        {
            return null;
        }

        if (request.TransportProxy is null && (string.IsNullOrEmpty(request.WsHost) || request.WsPort <= 0))
        {
            return ResolveEndpoint(request.Config, request.EngineLog, ct, checkPeer: true).Answered;
        }

        using var carrier = await StartCarrierAsync(request.Config, request.WsHost, request.WsPort, request.WsOffered,
            request.EngineLog, ct, transportProxy: request.TransportProxy, checkPeer: true).ConfigureAwait(false);
        return carrier is not null;
    }

    // Measures the destination the head left here. Only this process can excuse a socket from the tunnel, so a
    // run past it is handed over instead of attempted there.
    private void RunProbe(Intent intent)
    {
        var id = intent.GetStringExtra(VpnBridge.ExtraCommandId);
        var request = VpnBridge.ReadCommand<ProbeRequest>(id);
        if (request is null)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                var options = new TargetProbeOptions(request.Target, request.Path, request.Taken, request.UploadUrl,
                    socket => Protect(socket.Handle.ToInt32()), request.OwnUpload);
                var report = await TargetProbe.RunAsync(options, CancellationToken.None).ConfigureAwait(false);
                var payload = report.ToPayload();
                VpnBridge.WriteCommandResult(id!, payload);
            }
            catch (Exception ex)
            {
                global::Android.Util.Log.Warn("GeoVpnService", "the probe failed: " + ex);
                var report = TargetProbe.Refused(request.Target, request.Path, ProbeVerdicts.PathUnavailable);
                var payload = report.ToPayload();
                VpnBridge.WriteCommandResult(id!, payload);
            }
        });
    }

    // Names the causes worth telling apart; the rest stay unclassified and get the generic notice.
    private static ConnectFailureReason ReasonFor(Exception ex)
    {
        if (ex is TransportProxyFault fault)
        {
            return TransportProxyProbes.FailureReason(fault.Code);
        }

        return ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            ? ConnectFailureReason.EngineUnavailable
            : ConnectFailureReason.Unknown;
    }

    /// <summary>
    /// The route lists a session is built from, the local networks it keeps out of the tun, the ranges it sends
    /// direct and blocks, the addresses of the last session it still sends direct, and the addresses the names the
    /// route table holds came back with.
    /// </summary>
    private readonly record struct Materialized(
        IReadOnlyList<string> Tunneled,
        IReadOnlyList<string> Allowed,
        IReadOnlyList<string> Local,
        string Verdicts,
        IReadOnlyList<string> Direct,
        IReadOnlyList<string> Blocked,
        IReadOnlyList<string> Carried,
        NameAnswers? Answers);

    // What the route table alone decides, as the journal reads it: the ranges handed to the tun and the engine.
    // Nothing is met here, so no row carries a clock.
    private static SessionReport RoutedReport(GeoRoutingPlan plan, Materialized rules)
    {
        var rows = new List<LiveSession>();
        var listed = plan.HasRules || plan.TunnelApps.Count > 0;
        var reason = listed ? LiveSession.ReasonRange : LiveSession.ReasonConfig;
        foreach (var range in plan.BlockRoutes)
        {
            rows.Add(new LiveSession(range, "block", Path: LiveSession.PathBlock, Reason: reason));
        }

        foreach (var range in plan.DirectRoutes)
        {
            rows.Add(new LiveSession(range, "direct", Path: LiveSession.PathDirect, Reason: reason));
        }

        foreach (var range in listed ? plan.ProxyRoutes : rules.Tunneled)
        {
            rows.Add(new LiveSession(range, "proxy", Path: LiveSession.PathTunnel, Reason: reason));
        }

        var mode = plan.FullTunnel
            ? (listed ? SessionReport.ModeFull : SessionReport.ModeOff)
            : SessionReport.ModeSplit;
        return new SessionReport(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [.. rows.Take(SessionReport.MaxRows)],
            rows.Count,
            0,
            0,
            listed ? plan.ProxyRoutes.Count : rules.Tunneled.Count,
            plan.DirectRoutes.Count,
            plan.BlockRoutes.Count,
            mode);
    }

    // Whether the session raises the relay. Every byte it carries crosses userspace twice, so it stands only where
    // the route table cannot say the same thing: a part of the list decided on the fly, or every datagram on the
    // tunnel. A list holds to the table up to a fixed size whatever else it holds, so under it a vpn is shown to the
    // named applications alone. A configuration can also refuse the relay outright, and then the route table
    // decides alone.
    private static bool NeedsRelay(GeoRoutingPlan plan)
    {
        if (!RouteBudget.Relayable)
        {
            return false;
        }

        if (!plan.UseRouter)
        {
            Report("the configuration keeps the relay down, so the route table decides every destination and no "
                + "byte crosses userspace twice");
            return false;
        }

        if (plan.TunnelApps.Count > 0)
        {
            return true;
        }

        if (plan.AllUdp)
        {
            Report("every datagram rides the tunnel, so the relay stands to take the streams off it");
            return true;
        }

        if (plan.Live)
        {
            Note("tunnel", $"rules weighing {plan.LiveWeight} entries are decided on the fly: the ones heavier than half "
                + $"the threshold of {plan.SplitLimit} ({SettingKeys.SplitRouteLimit}) and the ones past it, while the "
                + $"route table holds the other {plan.HeldWeight}; the relay stands beside it");
            return true;
        }

        var names = plan.ProxyDomains.Count + plan.DirectDomains.Count + plan.BlockDomains.Count;
        var listed = plan.ProxyRoutes.Count + plan.DirectRoutes.Count + plan.BlockRoutes.Count;
        if (plan.FullTunnel)
        {
            var routes = SystemRoutes.Tunneled(plan.FullTunnel, plan.ProxyRoutes, plan.DirectRoutes, plan.BlockRoutes).Count;
            if (!RouteBudget.Fits(routes, names))
            {
                Report($"{routes} route(s) are more than establish() takes, so the relay decides the destinations instead");
                return true;
            }
        }

        Report($"the list weighs {SplitBudget.Weight(listed, names)} entries ({listed} range(s) and {names} name(s) at "
            + $"{SplitBudget.AddressesPerName} each), within the threshold of {plan.SplitLimit} the route table carries "
            + "on its own, so the relay stays down and nothing crosses it");
        return false;
    }

    // Parts the session tun is built from.
    private sealed record TunShape(
        string Config,
        string Name,
        string? AppMode,
        string[]? AppList,
        string[]? BypassApps,
        int Mtu,
        bool Ipv6,
        IReadOnlyList<string> Routes,
        IReadOnlyList<string> Servers,
        int ProxyPort,
        bool LocalInside);

    // Turns the rules into the two address lists a tunnel is built from. The part of the list the route table holds
    // becomes addresses here and stays that way for the session, its names included: a route table cannot be edited
    // once the tun is established, so the names are asked ahead, taken from the answers of the last connect, or left
    // for the name servers of the tunnel. Behind the relay the rest of the list is decided while the session runs,
    // and the mode only says where a destination no rule named belongs; a route table holds addresses and not
    // protocols, so the tun there carries every datagram except the direct ranges it leaves out. Of the addresses the
    // last session sent direct, only the ones this list still sends direct are carried over; they leave the route
    // table where the tun cannot leave them out by itself.
    private static async Task<Materialized> MaterializeAsync(GeoRoutingPlan plan, string config, IReadOnlyList<string> servers, bool relayed, IReadOnlyList<string> hot, bool routed, bool carveLocal, IReadOnlyList<string> pinned, bool resolveNames = true, IReadOnlyList<string>? networkDns = null, NameAnswers? known = null, CancellationToken ct = default)
    {
        var proxy = new List<string>(plan.ProxyRoutes);

        // The direct ranges of the list, less the addresses that ride the tunnel whatever it says; the ones the route
        // table holds leave the tun, unless the relay carries an application of the list, whose rule outranks them.
        var listedDirect = Spared(plan.DirectRoutes, pinned);
        var appsFirst = relayed && plan.TunnelApps.Count > 0;
        var direct = carveLocal && !appsFirst ? new List<string>(plan.Held(listedDirect)) : new List<string>();
        var block = new List<string>(plan.BlockRoutes);

        // The resolver rides the tunnel, so a query is answered where the traffic goes and not where the device sits.
        foreach (var server in servers)
        {
            proxy.Add(server + "/32");
        }

        foreach (var address in pinned)
        {
            if (!proxy.Contains(address, StringComparer.OrdinalIgnoreCase))
            {
                proxy.Add(address);
            }
        }

        // The segment the box sits on, as the interfaces report it.
        var local = new List<string>(LocalSubnets());
        if (local.Count == 0)
        {
            Report("no local subnet found, the tun will carry the network the device sits on as well");
        }

        // The name servers of the network under the tunnel sit beside that segment where the names are left to them.
        foreach (var server in networkDns ?? [])
        {
            if (!local.Contains(server))
            {
                local.Add(server);
            }
        }

        if (networkDns is { Count: > 0 })
        {
            Report($"the name servers of the network under the tunnel, {string.Join(", ", networkDns)}, stay outside the tun with it");
        }

        // The private networks the configuration itself reaches, less the ones the device stands in.
        var serverRoutes = plan.ServerPlan is { UseRoutes: true };
        var privateNetworks = plan.ServerPlan is null ? PrivateNetworks.ForTunnel(config, local) : [];
        foreach (var network in privateNetworks)
        {
            if (!proxy.Contains(network, StringComparer.OrdinalIgnoreCase))
            {
                proxy.Add(network);
            }
        }

        // Ranges the tun leaves out whatever the budget holds: the network the device sits on, and the addresses a
        // direct name resolved to.
        var kept = new List<string>();

        // Ranges the tun carries while the engine sends them out itself.
        var onPacket = new List<string>();

        // The network the device sits on, less the addresses that ride the tunnel whatever it is.
        var around = Spared(local, pinned);
        if (carveLocal)
        {
            direct.AddRange(around);
            kept.AddRange(around);
            if (appsFirst && listedDirect.Count > 0)
            {
                onPacket.AddRange(listedDirect);
                Report($"{listedDirect.Count} direct range(s) stay inside the tun and leave it on a protected socket, so "
                    + "an application the list names reaches them through the tunnel");
            }
        }
        else
        {
            onPacket.AddRange(around);
            onPacket.AddRange(listedDirect);
            Report($"{local.Count + plan.DirectRoutes.Count} local and direct range(s) stay inside the tun and "
                + "leave it on a protected socket, so an application reaches the network the device sits on");
        }

        // The names the route table holds; behind the relay the others are decided on contact.
        var heldProxy = plan.Held(plan.ProxyDomains);
        var heldDirect = plan.Held(plan.DirectDomains);
        var heldBlock = plan.Held(plan.BlockDomains);
        var heldNames = heldProxy.Count + heldDirect.Count + heldBlock.Count;

        if (relayed)
        {
            var liveRanges = plan.ProxyRoutes.Count + plan.DirectRoutes.Count
                - plan.Held(plan.ProxyRoutes).Count - plan.Held(plan.DirectRoutes).Count;
            var liveNames = plan.ProxyDomains.Count + plan.DirectDomains.Count + plan.BlockDomains.Count - heldNames;
            Report($"{Mode(plan)} tunnel behind the local proxy: {liveRanges} range(s) and {liveNames} name rule(s) "
                + $"decided on contact; a destination no rule names goes {(plan.FullTunnel ? "through the tunnel" : "direct")}");

            // A blocked name decided on contact is refused on the stream that carries it.
            if (plan.BlockDomains.Count > heldBlock.Count)
            {
                Report($"{plan.BlockDomains.Count - heldBlock.Count} blocked name(s) are refused on the relay; a "
                    + "datagram that never reaches it is stopped by a blocked range alone");
            }

            // A direct range the route table does not hold stays out of it: the shim decides it on the packet and
            // sends the datagram on its own protected socket.
            Report($"{plan.DirectRoutes.Count - plan.Held(plan.DirectRoutes).Count} direct range(s) are decided on the "
                + "packet, so a datagram to one of them leaves on a protected socket while the table stays short");

            if (plan.AllUdp)
            {
                Report("every datagram rides the tunnel, whoever sent it: only a direct range takes one off the "
                    + "route table");
            }
            else
            {
                Report("a socket that ignores the proxy still rides the tunnel: only datagrams take the direct "
                    + "path off the route table");
            }
        }

        var answers = default(NameAnswers);
        if (heldNames > 0 && resolveNames)
        {
            var clock = Stopwatch.StartNew();
            // The names become addresses under a deadline, so a catalogue of them cannot hold up the connect.
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(NameBudgetMs);
            var resolver = new GeoDomainRouteResolver();
            var named = await resolver.ResolveAsync(heldDirect, budget.Token).ConfigureAwait(false);
            var tunneled = await resolver.ResolveAsync(heldProxy, budget.Token).ConfigureAwait(false);
            var refused = await resolver.ResolveAsync(heldBlock, budget.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            answers = new NameAnswers(tunneled, named, refused);
            Report($"{heldNames} name rule(s) resolved to addresses in {clock.ElapsedMilliseconds} ms"
                + (budget.IsCancellationRequested ? ", the rest ran out of their time" : string.Empty)
                + "; a name that moves to another address will no longer match");
        }
        else if (heldNames > 0 && known is not null)
        {
            answers = known;
            Report($"{heldNames} name rule(s) start from the {known.Count} address(es) they came back with last time, "
                + "and are asked again once the tunnel carries");
        }
        else if (heldNames > 0)
        {
            Report($"{heldNames} name rule(s) wait for the name servers of the tunnel");
        }

        if (answers is not null)
        {
            proxy.AddRange(answers.Proxy);
            if (carveLocal && !appsFirst)
            {
                direct.AddRange(answers.Direct);
                kept.AddRange(answers.Direct);
            }
            else
            {
                onPacket.AddRange(answers.Direct);
            }

            block.AddRange(answers.Block);
        }

        // The engine decides the resolver, those networks and the names asked ahead as ranges of the list: behind the
        // relay a split hands a datagram no rule names to its owner, and a query to the resolver would leave past the
        // tunnel.
        var listed = new List<string>(proxy);

        var decided = new List<string>(listedDirect);
        decided.AddRange(onPacket);

        // The addresses of the last session this list still sends direct.
        var carried = SystemRoutes.Direct(hot, decided, block);
        if (carried.Count < hot.Count)
        {
            Report($"{hot.Count - carried.Count} of {hot.Count} address(es) the last session sent direct are not "
                + "direct under this list, so they go where it sends them");
        }

        // Excludes the last session's direct addresses at connect.
        var taken = routed && carried.Count > 0 && carveLocal
            ? SystemRoutes.Fit(plan.FullTunnel || relayed, proxy, direct, block, carried, RouteBudget.Max)
            : 0;
        if (taken > 0)
        {
            direct.AddRange(carried.Take(taken));
            kept.AddRange(carried.Take(taken));
            Report($"{taken} of {carried.Count} address(es) the last session used leave the tun from the start, so the "
                + "kernel carries them instead of the shim");
        }

        var whole = plan.FullTunnel || relayed || !carveLocal;
        var routes = SystemRoutes.Tunneled(whole, proxy, direct, block);
        if (routes.Count > RouteBudget.Max)
        {
            // establish() takes the table in one transaction, so the direct ranges leave it altogether and the
            // shim decides them on the packet instead.
            direct = new List<string>(kept);
            routes = SystemRoutes.Tunneled(whole, proxy, direct, block);
            Report($"{plan.DirectRoutes.Count} direct range(s) do not fit the {RouteBudget.Max} route(s) "
                + "establish() takes, so they are decided on the packet");
        }

        if (serverRoutes)
        {
            routes = [.. routes, .. plan.ProxyRoutes.Where(IsIpv6)];
        }
        else if (routes.Count == 0)
        {
            Report("the rules capture nothing, running the whole tunnel instead");
            routes = ["0.0.0.0/0"];
        }

        // A tun that carries everything needs a peer that carries everything, or a destination the rules never
        // named is dropped by the engine instead of leaving on a protected socket.
        var allowed = plan.FullTunnel || relayed || block.Count > 0 ? SystemRoutes.Allowed(block) : [];
        Report($"{Mode(plan)}: {routes.Count} route(s) into the tunnel, {block.Count} range(s) blocked, "
            + $"peer carries {(allowed.Count == 0 ? "what the config says" : allowed.Count + " range(s)")}");
        return new Materialized(routes, allowed, local, Verdicts(listed, decided, block), decided, block, carried, answers);
    }

    private ProxyRelay? CreateRelay(
        GeoRoutingPlan plan,
        string config,
        IReadOnlyList<string> pinned)
    {
        if (!NeedsRelay(plan))
        {
            return null;
        }

        var carried = Carried(plan, config, pinned);
        var self = global::Android.OS.Process.MyUid();
        return new ProxyRelay(carried, Protect, Report, ReportRelayError, self, RelayCaller,
            ResolveOwner, Refuse, System.Net.Dns.GetHostAddressesAsync);
    }

    private static void ReportRelayError(string operation, Exception error)
    {
        var message = $"{operation}: {error}";
        global::Android.Util.Log.Warn("ProxyRelay", message);
    }

    // The addresses that ride the tunnel whatever the network around the device: the resolvers and the way back to the
    // server that sends the signal to disconnect.
    private static IReadOnlyList<string> Pinned(IReadOnlyList<string> servers, SignalPlace? signal) =>
    [
        .. servers.Select(server => server + "/32")
            .Concat((signal?.Routes ?? []).Where(route => !route.Contains(':', StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal),
    ];

    // The ranges less the addresses pinned to the tunnel.
    private static IReadOnlyList<string> Spared(IReadOnlyList<string> ranges, IReadOnlyList<string> pinned)
    {
        if (pinned.Count == 0 || SystemRoutes.Captured(ranges, pinned).Count == 0)
        {
            return ranges;
        }

        return [.. SystemRoutes.Without(ranges, pinned), .. ranges.Where(range => range.Contains(':', StringComparison.Ordinal))];
    }

    // The plan with what rides the tunnel whatever the list says - the pinned addresses and the private networks the
    // configuration reaches - among its ranges, for the relay that decides a stream no rule names as direct; the
    // pinned addresses leave its direct ranges.
    private static GeoRoutingPlan Carried(GeoRoutingPlan plan, string config, IReadOnlyList<string> pinned)
    {
        var ranges = new List<string>(plan.ProxyRoutes);
        var local = LocalSubnets();
        var privateNetworks = plan.ServerPlan is null ? PrivateNetworks.ForTunnel(config, local) : [];
        foreach (var range in pinned.Concat(privateNetworks))
        {
            if (!ranges.Contains(range, StringComparer.OrdinalIgnoreCase))
            {
                ranges.Add(range);
            }
        }

        return plan with { ProxyRoutes = ranges, DirectRoutes = Spared(plan.DirectRoutes, pinned) };
    }

    // What the shim decides on the packet: block wins over direct, direct over proxy. The ranges stay inside the
    // process, so their number costs nothing here.
    private static string Verdicts(
        IReadOnlyList<string> proxy,
        IReadOnlyList<string> direct,
        IReadOnlyList<string> block)
    {
        var text = new StringBuilder();
        Append(text, block, "block");
        Append(text, direct, "direct");
        Append(text, proxy, "proxy");
        return text.ToString();

        static void Append(StringBuilder text, IReadOnlyList<string> ranges, string role)
        {
            foreach (var range in ranges)
            {
                if (range.Contains(':', StringComparison.Ordinal))
                {
                    continue;
                }

                text.Append(range).Append('=').Append(role).Append('\n');
            }
        }
    }

    private static string Mode(GeoRoutingPlan plan) => plan.FullTunnel ? "full" : "split";

    // Sets what the peer may carry so a blocked destination is dropped by the engine's own address lookup; an empty
    // list leaves the config's own one in place.
    private static string Restrict(string uapi, IReadOnlyList<string> allowed)
    {
        if (allowed.Count == 0)
        {
            return uapi;
        }

        var lines = new List<string>();
        var written = false;
        foreach (var line in uapi.Split('\n'))
        {
            if (!line.StartsWith("allowed_ip=", StringComparison.Ordinal) || line.Contains(':', StringComparison.Ordinal))
            {
                lines.Add(line);
                continue;
            }

            if (written)
            {
                continue;
            }

            foreach (var entry in allowed)
            {
                lines.Add("allowed_ip=" + entry);
            }

            written = true;
        }

        return string.Join('\n', lines);
    }

    // Reports a stage to the head and keeps it as the answer to a later query.
    private void Publish(VpnStage stage, string? detail, string? reason = null)
    {
        if (stage != _stage)
        {
            _stageSince = Java.Lang.JavaSystem.CurrentTimeMillis();
            _noticeReading = LinkReading.Empty;
        }

        _stage = stage;
        _detail = detail;
        _reason = reason;
        if (stage != VpnStage.Connecting)
        {
            _retry = 0;
            _retryPathIssue = DialPathIssue.None;
        }

        VpnBridge.WriteStage(stage, detail);
        if (stage == VpnStage.Connected)
        {
            TunnelGuard.Stood(this);
        }

        ShowStage();
        // Only a running tunnel can be asked whether the system holds it as the always-on one.
        var alwaysOn = Build.VERSION.SdkInt >= BuildVersionCodes.Q && IsAlwaysOn;
        VpnBridge.Publish(this, stage, detail, reason, alwaysOn, alwaysOn && IsLockdownEnabled, _retry, _retryPathIssue,
            _dialRequest?.SessionId);
    }

    private static void Report(string text)
    {
        global::Android.Util.Log.Info("GeoVpnService", text);
        VpnBridge.PublishTrace(global::Android.App.Application.Context, text);
    }

    // The tun captures the routes it is given; behind the relay that is everything but the local segment, and what
    // leaves on the physical path does so on a protected socket. A family the tunnel does not carry is left off the
    // tun altogether - the applications then get an unreachable address family instead of a silent stall, and the
    // VPN holds every uid, so nothing slips out beside it.
    private ParcelFileDescriptor? BuildTunnel(
        IReadOnlyList<string> addresses,
        string name,
        string? appMode,
        string[]? appList,
        string[]? bypassApps,
        int mtu,
        bool ipv6,
        IReadOnlyList<string> routes,
        IReadOnlyList<string> servers,
        IReadOnlyList<string> excluded,
        out string? error)
    {
        error = null;
        try
        {
            var builder = new Builder(this);
            builder.SetSession(name);

            foreach (var address in addresses)
            {
                if (!ipv6 && IsIpv6(address))
                {
                    continue;
                }

                var (ip, prefix) = SplitCidr(address);
                builder.AddAddress(ip, prefix);
            }

            foreach (var route in routes)
            {
                if (!ipv6 && IsIpv6(route))
                {
                    continue;
                }

                var (ip, prefix) = SplitCidr(route);
                builder.AddRoute(ip, prefix);
            }

            if (ipv6 && !routes.Any(IsIpv6))
            {
                builder.AddRoute("::", 0);
            }

            if (excluded.Count > 0)
            {
                Exclude(builder, excluded);
            }

            foreach (var server in servers)
            {
                builder.AddDnsServer(server);
            }

            builder.SetMtu(mtu);

            // The tunnel takes its meteredness from the network under it.
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
                builder.SetMetered(false);
            }

            _tunnelApps.Clear();
            foreach (var package in appList ?? [])
            {
                _tunnelApps.Add(package);
            }

            _owners.Clear();

            var allowListed = ApplyAppSplit(builder, appMode, appList);
            ApplyAppBypass(builder, bypassApps, allowListed);

            builder.SetBlocking(true);

            return builder.Establish();
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Error("GeoVpnService", "establish failed: " + ex);
            error = ex.GetType().Name;
            return null;
        }
    }

    private static void Exclude(Builder builder, IReadOnlyList<string> addresses)
    {
        try
        {
            foreach (var address in addresses)
            {
                builder.ExcludeRoute(new IpPrefix(InetAddress.GetByName(address)!, 32));
            }

            Report($"{addresses.Count} address(es) the last session used stay outside the tun, so the kernel "
                + "carries them instead of the shim");
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "excluding the addresses of the last session failed: " + ex);
        }
    }

    private async Task RefreshTunAsync(int handle, CancellationToken ct)
    {
        var changes = Channel.CreateBounded<byte>(1);
        if (!AwgEngine.WatchLiveAddresses(handle, Notify))
        {
            return;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                changes.Reader.TryRead(out _);
                var delay = RefreshTun(handle);
                if (delay is null)
                {
                    await changes.Reader.ReadAsync(ct).ConfigureAwait(false);
                    await Task.Delay(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
                }
                else
                {
                    using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    wake.CancelAfter(delay.Value);
                    try
                    {
                        await changes.Reader.ReadAsync(wake.Token).ConfigureAwait(false);
                    }
                    catch (System.OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                    }
                }
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            AwgEngine.StopWatchingLiveAddresses(handle);
        }

        void Notify() => changes.Writer.TryWrite(0);
    }

    private TimeSpan? RefreshTun(int handle)
    {
        lock (_swapGate)
        {
            var shape = _shape;
            if (shape is null || _handle != handle || _hold.Guard)
            {
                return null;
            }

            if (_stage != VpnStage.Connected)
            {
                return _stage == VpnStage.Connecting ? TimeSpan.FromSeconds(1) : null;
            }

            var live = AwgEngine.LiveAddresses(handle);
            var ttl = Math.Min(HotTtlSeconds, _ttlSeconds);
            var wanted = DirectAddresses(live, ttl, out var expires);
            if (wanted.Count == _excluded.Count && new HashSet<string>(wanted).SetEquals(_excluded))
            {
                return expires;
            }

            if (!Swap(handle, shape, wanted, out var error))
            {
                Report($"the tun could not be rebuilt around {wanted.Count} direct address(es): {error}");
                return TimeSpan.FromSeconds(5);
            }

            var added = wanted.Count - _excluded.Count;
            _excluded = wanted;
            Report($"{wanted.Count} address(es) decided direct now leave the tun on their own ({added:+#;-#;0})");
            return expires;
        }
    }

    // Puts a tun of this shape under the running engine.
    private bool Swap(int handle, TunShape shape, IReadOnlyList<string> excluded, out string? error)
    {
        // Announces the swap before the replacement is established.
        AwgEngine.PrepareSwap(handle, true);
        var addresses = WgConfigEditor.GetAddresses(shape.Config);
        var pfd = BuildTunnel(addresses, shape.Name, shape.AppMode, shape.AppList, shape.BypassApps, shape.Mtu,
            shape.Ipv6, shape.Routes, shape.Servers, excluded, out error);
        if (pfd is null)
        {
            AwgEngine.PrepareSwap(handle, false);
            return false;
        }

        var second = _hold.Guard ? Second(pfd) : null;
        var tunFd = pfd.DetachFd();
        if (AwgEngine.SwapTun(handle, tunFd))
        {
            Hold(second, Parts(shape.Config, shape.Name, shape.AppMode, shape.AppList, shape.BypassApps, shape.Mtu, shape.Ipv6,
                shape.Routes, shape.Servers, shape.ProxyPort, excluded));
            return true;
        }

        Close(second);
        AwgEngine.PrepareSwap(handle, false);
        ParcelFileDescriptor.AdoptFd(tunFd)?.Close();
        error = "the engine refused the rebuilt tun";
        return false;
    }

    // Addresses the engine decided direct, freshest first.
    private static IReadOnlyList<string> DirectAddresses(string? live) => DirectAddresses(live, HotTtlSeconds, out _);

    private static IReadOnlyList<string> DirectAddresses(string? live, int ttl, out TimeSpan? expires)
    {
        expires = null;
        if (string.IsNullOrEmpty(live))
        {
            return [];
        }

        var hot = new List<(string Address, int Age)>();
        foreach (var line in live.Split('\n'))
        {
            var parts = line.Split(' ');
            if (parts.Length == 3 && parts[1] == "direct"
                && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var age)
                && age < ttl)
            {
                hot.Add((parts[0], age));
            }
        }

        hot.Sort((left, right) => left.Age.CompareTo(right.Age));
        var selected = hot.Take(HotMax).ToArray();
        if (selected.Length > 0)
        {
            expires = TimeSpan.FromSeconds(ttl - selected[^1].Age);
        }

        return [.. selected.Select(item => item.Address)];
    }

    // Saves the session's direct addresses for the next one.
    private void KeepHotDirect()
    {
        try
        {
            var hot = DirectAddresses(AwgEngine.LiveAddresses(_handle));
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, HotFile);
            if (hot.Count == 0)
            {
                System.IO.File.Delete(path);
                return;
            }

            System.IO.File.WriteAllLines(path, hot);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "keeping the addresses of this session failed: " + ex);
        }
    }

    // Keeps the addresses this session decided for the next one, freshest first.
    private void KeepLive()
    {
        try
        {
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, LiveFile);
            var live = LiveLines(AwgEngine.LiveAddresses(_handle));
            if (live.Count == 0)
            {
                System.IO.File.Delete(path);
                return;
            }

            System.IO.File.WriteAllLines(path, live);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "keeping the decided addresses of this session failed: " + ex);
        }
    }

    // The freshest lines of a snapshot, no more than the next session takes back.
    private static IReadOnlyList<string> LiveLines(string? live)
    {
        if (string.IsNullOrEmpty(live))
        {
            return [];
        }

        var rows = new List<(string Line, int Age)>();
        foreach (var line in live.Split('\n'))
        {
            var parts = line.Split(' ');
            if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var age))
            {
                rows.Add((line, age));
            }
        }

        rows.Sort((left, right) => left.Age.CompareTo(right.Age));
        return [.. rows.Take(LiveMax).Select(row => row.Line)];
    }

    // The addresses of the last session, aged by the time the tunnel spent down.
    private string LiveCache()
    {
        try
        {
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, LiveFile);
            if (!System.IO.File.Exists(path))
            {
                return string.Empty;
            }

            var down = (int)Math.Max((DateTime.UtcNow - System.IO.File.GetLastWriteTimeUtc(path)).TotalSeconds, 0);
            var lines = new List<string>();
            foreach (var line in System.IO.File.ReadAllLines(path))
            {
                var parts = line.Split(' ');
                if (parts.Length == 3 && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var age))
                {
                    lines.Add($"{parts[0]} {parts[1]} {age + down}");
                }
            }

            return string.Join('\n', lines);
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading the decided addresses of the last session failed: " + ex);
            return string.Empty;
        }
    }

    private IReadOnlyList<string> HotDirect()
    {
        try
        {
            var path = System.IO.Path.Combine(FilesDir!.AbsolutePath!, HotFile);
            return System.IO.File.Exists(path) ? System.IO.File.ReadAllLines(path) : [];
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading the addresses of the last session failed: " + ex);
            return [];
        }
    }

    private static bool IsIpv6(string cidr) => cidr.Contains(':', StringComparison.Ordinal);

    /// <summary>
    /// Lists the IPv4 networks the physical interfaces sit on, as CIDRs.
    /// </summary>
    public static IEnumerable<string> LocalSubnets()
    {
        var found = new List<string>();
        try
        {
            foreach (var adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up
                    || adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || adapter.Name.StartsWith("tun", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    var cidr = Subnet(unicast);
                    if (cidr is not null && !found.Contains(cidr))
                    {
                        found.Add(cidr);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading local subnets failed: " + ex);
        }

        return found;
    }

    /// <summary>
    /// Where a client near this device points at the local proxy: the addresses and the links they were picked
    /// from, the networks the connectivity service names and the interfaces this process reads itself.
    /// </summary>
    public static LocalProxyServer.Reach ProxyReach()
    {
        var named = new List<LocalProxyServer.NamedLink>();
        try
        {
            if (Application.Context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager)
            {
                foreach (var network in manager.GetAllNetworks())
                {
                    var link = Link(manager, network);
                    if (link is not null)
                    {
                        named.Add(link);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading reachable addresses failed: " + ex);
        }

        return LocalProxyServer.Reachable(named, OwnLinks());
    }

    // The interfaces this process reads itself; none where the system refuses the list.
    private static IReadOnlyList<LocalProxyServer.AdapterView> OwnLinks()
    {
        try
        {
            return LocalProxyServer.Adapters();
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading the interfaces failed: " + ex);
            return [];
        }
    }

    // One network as the address pick reads it; null for a network the service tells nothing of.
    private static LocalProxyServer.NamedLink? Link(ConnectivityManager manager, Network network)
    {
        if (manager.GetLinkProperties(network) is not { } properties)
        {
            return null;
        }

        var addresses = new List<System.Net.IPAddress>();
        foreach (var entry in properties.LinkAddresses)
        {
            if (System.Net.IPAddress.TryParse(entry.Address?.HostAddress ?? string.Empty, out var address))
            {
                addresses.Add(address);
            }
        }

        var capabilities = manager.GetNetworkCapabilities(network);
        return new LocalProxyServer.NamedLink(properties.InterfaceName ?? string.Empty,
            Place(capabilities), addresses, capabilities?.HasTransport(TransportType.Wifi) ?? false);
    }

    // What a network is to the neighbours: a tunnel and a mobile link have none, a network the device serves is
    // marked local.
    private static LocalProxyServer.LinkPlace Place(NetworkCapabilities? capabilities)
    {
        if (capabilities is null
            || capabilities.HasTransport(TransportType.Vpn)
            || capabilities.HasTransport(TransportType.Cellular)
            || (OperatingSystem.IsAndroidVersionAtLeast(35) && capabilities.HasTransport(TransportType.Satellite)))
        {
            return LocalProxyServer.LinkPlace.Apart;
        }

        return OperatingSystem.IsAndroidVersionAtLeast(35) && capabilities.HasCapability(NetCapability.LocalNetwork)
            ? LocalProxyServer.LinkPlace.Served
            : LocalProxyServer.LinkPlace.Joined;
    }

    // The IPv4 networks of the mobile links.
    private List<string> MobileSubnets()
    {
        var found = new List<string>();
        try
        {
            var manager = _connectivity ??= (ConnectivityManager?)GetSystemService(ConnectivityService);
            foreach (var network in manager?.GetAllNetworks() ?? [])
            {
                if (manager!.GetNetworkCapabilities(network) is not { } capabilities
                    || !capabilities.HasTransport(TransportType.Cellular)
                    || manager.GetLinkProperties(network) is not { } link)
                {
                    continue;
                }

                foreach (var entry in link.LinkAddresses)
                {
                    if (System.Net.IPAddress.TryParse(entry.Address?.HostAddress ?? string.Empty, out var address)
                        && Subnet(address, entry.PrefixLength) is { } cidr)
                    {
                        found.Add(cidr);
                    }
                }
            }
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "reading the mobile networks failed: " + ex);
        }

        return found;
    }

    private static string? Subnet(UnicastIPAddressInformation unicast) => Subnet(unicast.Address, unicast.PrefixLength);

    private static string? Subnet(System.Net.IPAddress address, int prefix)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        // /31 and /32 name a host and /0 the whole internet; neither is a network the device shares with anything.
        if (prefix is <= 0 or >= 31 || !GeoIpRanges.TryToNumeric(address, out var value))
        {
            return null;
        }

        var network = value & (uint.MaxValue << (32 - prefix));

        // APIPA 169.254/16 is a link with nothing behind it.
        if ((network & 0xFFFF0000u) == 0xA9FE0000u)
        {
            return null;
        }

        return GeoIpRanges.Format(network) + "/" + prefix;
    }

    // Names the application behind a stream handed over by the tun, by the pair it was opened for; null when the
    // system will not tell. The manager and the packages a uid owns are held: each costs a round trip into another
    // process, and neither changes while the tunnel stands.
    private string? ResolveOwner(System.Net.IPEndPoint peer, System.Net.IPEndPoint destination)
    {
        return ResolveOwner(peer, destination, TcpProtocol);
    }

    private string? ResolveOwner(System.Net.IPEndPoint peer, System.Net.IPEndPoint destination, int protocol)
    {
        try
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.Q)
            {
                return null;
            }

            var manager = _connectivity ??= (ConnectivityManager?)GetSystemService(ConnectivityService);
            var remote = new InetSocketAddress(destination.Address.ToString(), destination.Port);
            var local = new InetSocketAddress(peer.Address.ToString(), peer.Port);
            var uid = manager?.GetConnectionOwnerUid(protocol, local, remote) ?? -1;
            if (uid < 0)
            {
                return null;
            }

            return _packages.GetOrAdd(uid, static (id, service) => service.Named(id), this);
        }
        catch (Java.Lang.Exception)
        {
            return null;
        }
    }

    // The uid behind the calling end of a connection to the relay; -1 when the system will not tell.
    private int RelayCaller(System.Net.IPEndPoint peer, System.Net.IPEndPoint relay)
    {
        try
        {
            if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                return -1;
            }

            var manager = _connectivity ??= (ConnectivityManager?)GetSystemService(ConnectivityService);
            var local = new InetSocketAddress(peer.Address.ToString(), peer.Port);
            var remote = new InetSocketAddress(relay.Address.ToString(), relay.Port);
            return manager?.GetConnectionOwnerUid(TcpProtocol, local, remote) ?? -1;
        }
        catch (Java.Lang.Exception)
        {
            return -1;
        }
    }

    // Whose flow this is, held for a moment: a program that ends between two datagrams takes its socket out of the
    // table the system answers from, and the answer it earned stands in for it until the moment passes.
    private int Owner(int protocol, uint source, ushort sourcePort, uint destination, ushort destinationPort)
    {
        // The answers of the listener of the signal to disconnect are this process's own.
        if (protocol == TcpProtocol && _signal is { } signal && signal.Answers(source, sourcePort, destination))
        {
            return OwnerSelf;
        }

        var flow = (protocol, source, sourcePort, destination, destinationPort);
        var now = System.Environment.TickCount64;
        if (_owners.TryGetValue(flow, out var held) && held.Until > now)
        {
            return held.Verdict;
        }

        var verdict = Ask(protocol, source, sourcePort, destination, destinationPort);
        if (verdict == OwnerOther)
        {
            return verdict;
        }

        if (_owners.Count > OwnersHeld)
        {
            Forget(now);
        }

        _owners[flow] = (verdict, now + OwnerHoldMs);
        return verdict;
    }

    // Drops the verdicts whose moment has passed.
    private void Forget(long now)
    {
        foreach (var pair in _owners)
        {
            if (pair.Value.Until <= now)
            {
                _owners.TryRemove(pair.Key, out _);
            }
        }
    }

    // Whose connection this is: this process, an application the rules name, or neither. Our own connections ride
    // the tunnel, or they would come back into the hand-over they came from; a named application rides it because
    // the rules say so, and its datagrams go where its streams go.
    private int Ask(int protocol, uint source, ushort sourcePort, uint destination, ushort destinationPort)
    {
        try
        {
            var manager = _connectivity ??= (ConnectivityManager?)GetSystemService(ConnectivityService);
            var local = new InetSocketAddress(Dotted(source), sourcePort);
            var remote = new InetSocketAddress(Dotted(destination), destinationPort);
            var uid = manager?.GetConnectionOwnerUid(protocol, local, remote) ?? -1;
            if (uid < 0)
            {
                return OwnerOther;
            }

            if (uid == global::Android.OS.Process.MyUid())
            {
                return OwnerSelf;
            }

            var named = _packages.GetOrAdd(uid, static (id, service) => service.Named(id), this);
            return _tunnelApps.Contains(named) ? OwnerNamed : OwnerOther;
        }
        catch (Java.Lang.Exception)
        {
            return OwnerOther;
        }
    }

    // An address written the way the system takes it.
    private static string Dotted(uint address) =>
        $"{(address >> 24) & 0xFF}.{(address >> 16) & 0xFF}.{(address >> 8) & 0xFF}.{address & 0xFF}";

    // The package a uid owns, or the uid itself where the system names none.
    private string Named(int uid)
    {
        var packages = PackageManager?.GetPackagesForUid(uid);
        return packages is { Length: > 0 } ? packages[0] : "uid:" + uid;
    }

    // Logs what the tunnel carried and how the engine decided the packets; the relay adds its own share when it runs.
    private async Task ReportShareAsync(ProxyRelay? relay, CancellationToken ct)
    {
        var reports = 0;
#if DEBUG_COMMANDS
        var startupTrim = VpnBridge.StartupMemoryTrimEnabled;
        Report($"startup memory trim: {(startupTrim ? "on" : "off")}");
#else
        const bool startupTrim = true;
#endif
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(ReportIntervalMs, ct).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }

            var handle = _handle;
            if (handle < 0)
            {
                if (_xray is null)
                {
                    return;
                }

                if (_proxy is { } proxy)
                {
                    TellProxy(proxy, false);
                }

                continue;
            }

            reports++;
            if (startupTrim && reports <= EngineTrimReports)
            {
#if DEBUG_COMMANDS
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
                if (reports == 1)
                {
                    Trim();
                }
                else
                {
                    AwgEngine.ReturnMemory();
                }
#if DEBUG_COMMANDS
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                Report($"startup memory trim {reports}: {elapsed.TotalMilliseconds:F1} ms");
#endif
            }

            var tunnel = Interlocked.Read(ref _reportedTunnelBytes);
            WriteSessionDetails(handle);
            if (relay is not null)
            {
                var share = tunnel > 0 ? relay.Bytes * 100 / tunnel : 0;
                Report($"{relay.Snapshot()}; tunnel {tunnel / 1024} KiB, relayed {share}%");
                var strangers = relay.TakeStrangers();
                if (strangers > 0)
                {
                    Report($"relay: {strangers} connection(s) not handed over by this application closed in "
                        + $"{ReportIntervalMs / 1000} s");
                }
            }
            else
            {
                Report($"tunnel {tunnel / 1024} KiB");
            }

            var stats = AwgEngine.Stats(handle);
            if (!string.IsNullOrEmpty(stats))
            {
                Report("verdicts: " + stats);
            }

            if (reports % MemoryEveryReports == 0)
            {
                var engine = AwgEngine.Memory();
                Report(Memory(engine));
                if (MemoryReport.EngineHeldFree(engine) >= EngineReturnBytes)
                {
                    AwgEngine.ReturnMemory();
                }
            }
        }
    }

    private void WriteSessionDetails(int handle, bool reopened = false)
    {
        lock (_releaseGate)
        {
            if (handle < 0 || _handle != handle || _reports is null)
            {
                return;
            }

            var now = System.Environment.TickCount64;
            if (!_reportWindowShown && !reopened && _sessionsWrittenAt != 0
                && now - _sessionsWrittenAt < HiddenSessionsIntervalMs)
            {
                return;
            }

            var report = _relay?.Sessions() ?? _routed;
            if (report is not null)
            {
                var recorded = report with { UnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                VpnBridge.WriteSessions(recorded);
                _sessionsWrittenAt = now;
            }
        }
    }

    // What this process holds in memory: its size as the system counts it, the managed heap and the engine.
    private static string Memory(string? engine)
    {
        return MemoryReport.Compose(global::Android.OS.Debug.Pss * 1024, GC.GetTotalMemory(false),
            GC.GetGCMemoryInfo().HeapSizeBytes, GC.CollectionCount(0), GC.CollectionCount(GC.MaxGeneration), engine);
    }

    // Collects what a raise left behind in both runtimes and gives the memory back to the system.
    private static void Trim()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        AwgEngine.ReturnMemory();
    }

    private async Task<bool?> WaitForTrafficAsync(LinkLossProbe loss, Func<bool?> reaches, int handle, CancellationToken ct)
    {
        if (_handle != handle || ct.IsCancellationRequested)
        {
            return false;
        }

        if (loss.Answering)
        {
            return true;
        }

        if (reaches() is false)
        {
            return null;
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromSeconds(TrafficWaitSeconds));
        try
        {
            await loss.WaitForFirstAnswerAsync(wait.Token).ConfigureAwait(false);
            return _handle == handle && !ct.IsCancellationRequested;
        }
        catch (System.OperationCanceledException) when (wait.IsCancellationRequested)
        {
            return !ct.IsCancellationRequested && _handle == handle && !loss.Answering && reaches() is false
                ? null
                : !ct.IsCancellationRequested && _handle == handle && loss.Answering;
        }
    }

    private async Task<long> WaitForHandshakeAsync(int handle, bool untilAnswered, CancellationToken ct)
    {
        var carried = _xhttp is not null || _carrier is not null;
        var waitSeconds = carried ? LinkRecovery.CarrierDeadSeconds : HandshakeWaitSeconds;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!untilAnswered)
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(waitSeconds));
        }

        var signals = Channel.CreateBounded<byte>(1);
        var watching = AwgEngine.WatchPeerActivity(handle, Notify);
        try
        {
            while (_handle == handle && !deadline.IsCancellationRequested)
            {
                if (_xhttp is { } carrier && !carrier.IsRunning)
                {
                    Report("the HTTP GET carrier stopped before the peer answered");
                    return 0;
                }

                var seen = PeerHandshake(AwgEngine.GetConfig(handle));
                if (seen > 0)
                {
                    return seen;
                }

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                if (!watching || carried || untilAnswered)
                {
                    wake.CancelAfter(watching ? TimeSpan.FromSeconds(5) : TimeSpan.FromMilliseconds(HandshakePollMs));
                }

                try
                {
                    await signals.Reader.ReadAsync(wake.Token).ConfigureAwait(false);
                    var committed = TimeSpan.FromMilliseconds(50);
                    await Task.Delay(committed, deadline.Token).ConfigureAwait(false);
                }
                catch (System.OperationCanceledException) when (!deadline.IsCancellationRequested)
                {
                }
            }
        }
        catch (System.OperationCanceledException) when (deadline.IsCancellationRequested)
        {
        }
        finally
        {
            if (watching)
            {
                AwgEngine.StopWatchingPeerActivity(handle);
            }
        }

        return _handle == handle && !ct.IsCancellationRequested ? PeerHandshake(AwgEngine.GetConfig(handle)) : 0;

        void Notify() => signals.Writer.TryWrite(0);
    }

    private void Watch(Intent intent)
    {
        var watch = intent.GetStringExtra(VpnBridge.ExtraLinkWatch);
        var name = intent.GetStringExtra(VpnBridge.ExtraLinkConfig);
        var request = DialState().Request;
        lock (_releaseGate)
        {
            var previous = _linkObservation;
            _linkObservation = null;
            if (watch is { Length: > 0 } && name is { Length: > 0 }
                && request?.Name == name && _loss is { } loss)
            {
                _linkObservation = loss.Observe(reading =>
                {
                    var sample = new LinkUpdate(watch, name, reading);
                    VpnBridge.PublishLinkSample(this, sample);
                });
            }

            previous?.Dispose();
        }
    }

    // Tells the head when the peer last answered, what the link carries, and how often the session is
    // re-established, so a tunnel that is up but dead shows as such there.
    private async Task ReportLinkAsync(LinkLossProbe loss, int churnPerMinute, CancellationToken ct)
    {
        // Counts the sleep of this session from its first look.
        lock (_sleepGate)
        {
            _sleepSeen = -1;
        }

        var meter = new LinkMeter { ChurnPerMinute = churnPerMinute };
        var reported = LinkReading.Empty;
        var handshake = 0L;
        var lastRx = -1L;
        var lastTx = -1L;
        var gaveUp = false;
        var echoed = default(string);
        var causeTold = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(LinkIntervalMs, ct).ConfigureAwait(false);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }

            var handle = _handle;
            if (handle < 0)
            {
                return;
            }

            if (_xhttp is { } carrier && !carrier.IsRunning)
            {
                if (Reraise("the HTTP GET carrier stopped"))
                {
                    return;
                }

                continue;
            }

            var uapi = AwgEngine.GetConfig(handle);
            RenewAfterSleep(handle, uapi);
            var seen = PeerHandshake(uapi);
            var (rx, tx) = PeerBytes(uapi);
            if (!ct.IsCancellationRequested && _handle == handle)
            {
                Interlocked.Exchange(ref _reportedTunnelBytes, rx + tx);
            }
            var reading = meter.Sample(rx, tx, seen, loss.Percent, loss.RttMs, loss.Streak, loss.Now);
            if (loss.Target is { } target && !string.Equals(target, echoed, StringComparison.Ordinal))
            {
                echoed = target;
                Report($"the loss of the tunnel is measured by echoes to {target}");
            }

            var moved = new LinkSample(tx > lastTx, rx > lastRx, loss.RecentPercent, reading.Churning,
                seen > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seen) : 0,
                lastTx < 0 ? 0 : Math.Max(0, tx - lastTx),
                lastRx < 0 ? 0 : Math.Max(0, rx - lastRx));
            lastRx = rx;
            lastTx = tx;
            WatchNetworks(seen, reading);
            _noticeReading = reading;
            if (_screenOn)
            {
                ShowStage();
            }

            // A session that has not been answered yet is still coming up, and the ladder judges nothing until it is.
            var carried = _xhttp is not null || _carrier is not null;
            var step = seen > 0 ? _recovery.Sample(moved, System.Environment.TickCount64, rebindOnSilence: !carried,
                deadSeconds: carried ? LinkRecovery.CarrierDeadSeconds : LinkRecovery.DeadSeconds) : null;
            if (!_recovery.Repairing)
            {
                causeTold = false;
            }

            if (step is { } asked)
            {
                if (!causeTold)
                {
                    causeTold = true;
                    _ = Task.Run(() => TellCauseAsync(seen));
                }

                if (Repair(handle, asked))
                {
                    return;
                }
            }

            if (_recovery.GivenUp && !gaveUp)
            {
                gaveUp = true;
                var text = $"{_recovery.Reason}, and {_recovery.Attempt} attempts to raise the session again did not "
                    + "bring it back; nothing further is tried until the network changes or you connect again";
                Report(text);
                Note("tunnel", text);
            }

            var told = Told(seen);
            var clients = _proxy is { } proxy && TellProxy(proxy, false);
            if (told == handshake && !reading.DiffersFrom(reported) && !clients)
            {
                continue;
            }

            handshake = told;
            reported = reading;
            PublishLink(told, reading);
        }
    }

    // Carries out a step of the ladder and tells whether the session is being raised again.
    private bool Repair(int handle, RecoveryStep step)
    {
        if (step != RecoveryStep.Rebind)
        {
            return Reraise($"{_recovery.Reason}; raising the session again (attempt {_recovery.Attempt})");
        }

        // A carried tunnel dials its carrier on the loopback, where another port changes nothing: its carrier opens
        // another websocket beside the one in use instead.
        if (_xhttp is not null)
        {
            return Reraise($"{_recovery.Reason}; raising the HTTP GET session again");
        }

        if (_carrier is { } carrier)
        {
            var renewed = carrier.Renew();
            var said = $"{_recovery.Reason}; opening another websocket beside the one in use (attempt {_recovery.Attempt})"
                + (renewed ? string.Empty : " - the carrier has none in use, or is trying another already");
            Report(said);
            Note("tunnel", said);
            if (renewed)
            {
                _session.Repaired(RecoveryStep.Carrier);
                KeepMarks();
            }

            return false;
        }

        var rebound = AwgEngine.Rebind(handle);
        var text = $"{_recovery.Reason}; binding the tunnel to another source port (attempt {_recovery.Attempt})"
            + (rebound ? string.Empty : " - the engine would not take it");
        Report(text);
        Note("tunnel", text);
        if (rebound)
        {
            _session.Repaired(step);
            KeepMarks();
        }

        return false;
    }

    // Keeps the addresses of the bases of rules and updates while the tunnel carries, to knock at them once it stops.
    private async Task KeepBasesAsync()
    {
        try
        {
            _bases = await LinkCause.ResolveAsync(_baseUrls, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Report($"the addresses of the bases of rules and updates were not kept: {ex.Message}");
        }
    }

    // Writes to the journal where a tunnel that stopped carrying is broken, from knocks outside it.
    private async Task TellCauseAsync(long seen)
    {
        try
        {
            var (server, port) = _reach;
            var options = new LinkCauseOptions(
                AndroidNetworks.Read(this).Under != NetworkSnapshot.NoNetwork,
                LocalGateway.Find(),
                server,
                port,
                _bases,
                seen > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seen) : -1,
                socket => Protect(socket.Handle.ToInt32()));
            var report = await LinkCause.FindAsync(options, CancellationToken.None).ConfigureAwait(false);
            var text = $"the tunnel carries nothing: {report.Text} ({report.Cause})";
            Report(text);
            Note("tunnel", text);
        }
        catch (Exception ex)
        {
            Report($"where the tunnel is broken was not found: {ex.Message}");
        }
    }

    // The address the engine dials outside the tunnel, as the configuration names it once resolved.
    private static System.Net.IPAddress? DialledAddress(string config)
    {
        var endpoint = WgConfigEditor.GetEndpoint(config) ?? string.Empty;
        var colon = endpoint.LastIndexOf(':');

        return colon > 0 && System.Net.IPAddress.TryParse(endpoint[..colon].Trim('[', ']'), out var address) ? address : null;
    }

    // Writes the marks of the session where the head reads them.
    private void KeepMarks()
    {
        VpnBridge.WriteMarks(_session.ToPayload());
    }

    // Notes what changed around the tunnel since the last look: the network the device sits on, how names resolve,
    // and whether the system still reaches the internet through the tunnel.
    private void WatchNetworks(long handshake, LinkReading reading)
    {
        // Without the watch every look reads; with it, a look after a change, while the tunnel waits to be validated,
        // and one in twelve.
        if (_networks is not null && !_networkLooks.Due(_unvalidatedSince != 0))
        {
            return;
        }

        var view = AndroidNetworks.Read(this);
        if (view.Under.Length > 0)
        {
            var under = view.UnderText;
            if (_underNoted is not null && !string.Equals(under, _underNoted, StringComparison.Ordinal))
            {
                Note("network", $"the device now sits on {under} (was {_underNoted})");
            }

            _underNoted = under;
        }

        var now = SystemClock.ElapsedRealtime();
        if (view.TunnelValidated == false)
        {
            if (_unvalidatedSince == 0)
            {
                _unvalidatedSince = now;
            }

            var seconds = (now - _unvalidatedSince) / 1000;
            if (!_unvalidatedNoted && seconds >= UnvalidatedNoteSeconds)
            {
                _unvalidatedNoted = true;
                var age = handshake > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - handshake) : -1;
                var snapshot = new NetworkSnapshot(ConnectionStatus.Connected, age, reading.RxBitsPerSecond,
                    reading.LossPercent, reading.Churning, view.Under, view.UnderValidated, view.TunnelValidated,
                    view.PrivateDnsHost, view.PrivateDnsActive);
                Note("network", $"the system has not validated the tunnel for {seconds} s: {snapshot.Describe()}");
            }

            return;
        }

        if (view.TunnelValidated != true)
        {
            return;
        }

        if (_unvalidatedNoted)
        {
            Note("network", $"the system validated the tunnel again after {(now - _unvalidatedSince) / 1000} s");
        }

        _unvalidatedSince = 0;
        _unvalidatedNoted = false;

        // Private DNS is read on a validated tunnel only: a fresh one has not upgraded to it yet.
        var dns = view.PrivateDnsText;
        if (view.PrivateDnsActive is not null && !string.Equals(dns, _privateDnsNoted, StringComparison.Ordinal))
        {
            if (_privateDnsNoted is not null || view.PrivateDnsHost is not null)
            {
                Note("network", _privateDnsNoted is null ? $"private DNS {dns}" : $"private DNS {dns} (was {_privateDnsNoted})");
            }

            _privateDnsNoted = dns;
        }
    }

    // Remembers when the screen went off and, once it comes back, hands the look at the session to a worker.
    private void OnScreen(Intent intent)
    {
        if (intent.Action == Intent.ActionScreenOff)
        {
            _screenOn = false;
            _screenOffElapsed = SystemClock.ElapsedRealtime();
            _screenOffUptime = SystemClock.UptimeMillis();
            return;
        }

        if (intent.Action != Intent.ActionScreenOn)
        {
            return;
        }

        _screenOn = true;
        var since = _screenOffElapsed;
        var off = since < 0 ? -1 : SystemClock.ElapsedRealtime() - since;
        var asleep = since < 0 ? 0 : Math.Max(0, off - (SystemClock.UptimeMillis() - _screenOffUptime));
        _screenOffElapsed = -1;
        _ = Task.Run(() => Woke(off, asleep));
    }

    // Puts the stage back on the notification and, after a while off, tells how long the device slept and what the
    // session looked like on waking.
    private void Woke(long off, long asleep)
    {
        try
        {
            ShowStage();
            var handle = _handle;
            if (off < WakeNoteMs || _stage != VpnStage.Connected || handle < 0)
            {
                return;
            }

            var uapi = AwgEngine.GetConfig(handle);
            var (rx, _) = PeerBytes(uapi);
            Note("sleep", $"the screen came on after {Span(off)} off, {Span(asleep)} of it asleep; the peer last answered "
                + Age(PeerHandshake(uapi)));
            RenewAfterSleep(handle, uapi);
            _ = Task.Run(() => FollowWakeAsync(handle, rx));
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "the look at the session after the screen came on failed: " + ex);
        }
    }

    // Tells whether the session carried again shortly after waking.
    private async Task FollowWakeAsync(int handle, long rx)
    {
        await Task.Delay(WakeFollowMs).ConfigureAwait(false);
        var after = $"{WakeFollowMs / 1000} s after waking";
        if (_handle != handle)
        {
            Note("sleep", _handle < 0 ? $"{after} the tunnel is down" : $"{after} the session has been raised again");
            return;
        }

        var uapi = AwgEngine.GetConfig(handle);
        var (received, _) = PeerBytes(uapi);
        Note("sleep", $"{after} the tunnel received {received - rx} bytes; the peer last answered {Age(PeerHandshake(uapi))}");
    }

    // Renews the session keys once the sleep since the last handshake has left the engine counting them younger than
    // the server does.
    private void RenewAfterSleep(int handle, string? uapi)
    {
        var seen = PeerHandshake(uapi);
        var sleep = SystemClock.ElapsedRealtime() - SystemClock.UptimeMillis();
        lock (_sleepGate)
        {
            if (seen != _answered)
            {
                _answered = seen;
                _sleepAtAnswer = _sleepSeen >= 0 ? _sleepSeen : sleep;
            }

            _sleepSeen = sleep;
            var age = seen > 0 ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seen : -1;
            var slept = sleep - _sleepAtAnswer;
            if (seen == _renewedAfter || !HandshakeAge.OutlivedBySleep(age, slept, _rekeySeconds) || !AwgEngine.Renew(handle))
            {
                return;
            }

            _renewedAfter = seen;
            _renewUntil = System.Environment.TickCount64 + RenewHoldMs;
            var text = $"the session is {age} s old, {Span(slept)} of it asleep, which the engine does not count; its keys "
                + "were renewed, so the next packet opens a handshake";
            Report(text);
            Note("tunnel", text);
            PublishLink(0, _linkReading);
        }
    }

    // The handshake the head is told: none while renewed keys wait for their first answer.
    private long Told(long seen)
    {
        lock (_sleepGate)
        {
            return seen == _renewedAfter && System.Environment.TickCount64 < _renewUntil ? 0 : seen;
        }
    }

    // A stretch of time in the unit it reads best in.
    private static string Span(long ms)
    {
        var seconds = ms / 1000;
        if (seconds < 120)
        {
            return $"{seconds} s";
        }

        var minutes = seconds / 60;
        return minutes < 120 ? $"{minutes} min" : $"{minutes / 60} h {minutes % 60} min";
    }

    // How long ago the peer answered, by the wall clock.
    private static string Age(long unixSeconds)
    {
        return unixSeconds > 0 ? $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unixSeconds} s ago" : "never";
    }

    // Tells the head an event it keeps whatever its capture floor is, and keeps it for a head that is not there.
    private static void Note(string source, string text)
    {
        global::Android.Util.Log.Warn("GeoVpnService", source + " " + text);
        VpnBridge.KeepNote(source, text);
        VpnBridge.PublishNote(global::Android.App.Application.Context, source, text);
    }

    // What the peer has carried, received and sent apart.
    private static (long Rx, long Tx) PeerBytes(string? uapi)
    {
        var rx = 0L;
        var tx = 0L;
        foreach (var line in (uapi ?? string.Empty).Split('\n'))
        {
            if (line.StartsWith("rx_bytes=", StringComparison.Ordinal)
                && long.TryParse(line[(line.IndexOf('=') + 1)..].Trim(), out var received))
            {
                rx += received;
            }
            else if (line.StartsWith("tx_bytes=", StringComparison.Ordinal)
                && long.TryParse(line[(line.IndexOf('=') + 1)..].Trim(), out var sent))
            {
                tx += sent;
            }
        }

        return (rx, tx);
    }

    // The peer's last handshake in unix seconds; 0 before it has ever answered.
    private static long PeerHandshake(string? uapi)
    {
        foreach (var line in (uapi ?? string.Empty).Split('\n'))
        {
            if (line.StartsWith("last_handshake_time_sec=", StringComparison.Ordinal)
                && long.TryParse(line[(line.IndexOf('=') + 1)..].Trim(), out var seconds))
            {
                return seconds;
            }
        }

        return 0;
    }

    // Restricts the tunnel to (or excludes) the given app packages: "include" = only these apps use the tunnel,
    // "exclude" = every app but these. A stale/uninstalled package is skipped so it cannot fail establish. An
    // allow list carries this application too: the relay serves the proxy the tunnel offers, and left off the list
    // it sends every proxied byte beside the tunnel instead of into it.
    private bool ApplyAppSplit(Builder builder, string? mode, string[]? packages)
    {
        if (packages is not { Length: > 0 } || string.IsNullOrEmpty(mode))
        {
            return false;
        }

        var exclude = string.Equals(mode, "exclude", StringComparison.Ordinal);
        // The relay names the application behind every connection, so the named ones ride the tunnel from there and
        // the tun keeps carrying them all. An allow list here would send every other application past every rule.
        if (!exclude && _proxyPort > 0)
        {
            Report($"{packages.Length} named application(s) ride the tunnel by connection, not by an allow list");
            return false;
        }

        var applied = 0;
        foreach (var package in packages)
        {
            if (string.IsNullOrWhiteSpace(package))
            {
                continue;
            }

            if (Listed(builder, exclude, package))
            {
                applied++;
            }
            else
            {
                Report($"the routing list names {package}, which is not installed here");
            }
        }

        if (!exclude && applied > 0 && PackageName is { Length: > 0 } self && Listed(builder, false, self))
        {
            Report($"{applied} application(s) ride the tunnel, and this one with them to carry their proxy");
        }

        return !exclude && applied > 0;
    }

    // Keeps the named applications out of the tunnel altogether: the system routes them off the tun and reports
    // them a plain network, so an application that refuses to run under a vpn sees none.
    private void ApplyAppBypass(Builder builder, string[]? packages, bool allowListed)
    {
        if (packages is not { Length: > 0 })
        {
            return;
        }

        if (allowListed)
        {
            Report($"{packages.Length} application(s) named off the tunnel are outside it already, since only the "
                + "listed ones enter it");
            return;
        }

        var applied = 0;
        foreach (var package in packages)
        {
            if (string.IsNullOrWhiteSpace(package))
            {
                continue;
            }

            if (Listed(builder, true, package))
            {
                applied++;
            }
            else
            {
                Report($"the routing list keeps {package} off the tunnel, which is not installed here");
            }
        }

        if (applied > 0)
        {
            Report($"{applied} application(s) stay off the tunnel and see no vpn on this device");
        }
    }

    // Puts one package on the builder's allow or deny list; false when it is not installed here.
    private static bool Listed(Builder builder, bool exclude, string package)
    {
        try
        {
            if (exclude)
            {
                builder.AddDisallowedApplication(package);
            }
            else
            {
                builder.AddAllowedApplication(package);
            }

            return true;
        }
        catch (global::Android.Content.PM.PackageManager.NameNotFoundException)
        {
            return false;
        }
    }

    // The websocket the tunnel is carried inside when the configuration asks for one: at the front its server
    // offers, which takes the token of the config, else at the address the head passes. The front is resolved
    // here, while the machine still answers lookups of its own, and the carrier's socket is excused from the
    // tunnel, or it would be asked to carry itself.
    private async Task<TransportCarrier?> StartCarrierAsync(string config, string? host, int port, bool offered, int engineLog,
        CancellationToken ct, string? name = null, ResolvedTransportProxy? transportProxy = null, string sessionId = "", bool checkPeer = false)
    {
        var proxy = transportProxy?.Record?.Proxy;
        if (transportProxy is not null && proxy is null)
        {
            throw new TransportProxyFault("bad-proxy");
        }

        if (proxy is null && (string.IsNullOrEmpty(host) || port <= 0))
        {
            return null;
        }

        var legacy = WsEndpoint.Of(host, port, WgConfigEditor.GetEndpoint(config), string.Empty);
        var addresses = ResolvePhysical(proxy?.Host ?? legacy.Host);
        if (addresses.Length == 0)
        {
            throw new TransportProxyFault("proxy-dns-failed");
        }

        var fault = default(TransportProxyFault);
        for (var index = 0; index < addresses.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var address = addresses[index];
            var carrier = default(TransportCarrier);
            var alternate = index + 1 < addresses.Length;
            using var opening = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (alternate)
            {
                opening.CancelAfter(AlternateWaitMs);
            }

            try
            {
                carrier = transportProxy is { } selected
                    ? await StartSelectedCarrierAsync(config, selected, address, opening.Token).ConfigureAwait(false)
                    : StartLegacyCarrier(config, legacy with { Offered = offered }, address, name, sessionId);
                var dialled = WgConfigEditor.SetEndpoint(config, $"{ProxyHost}:{carrier.LocalPort}");
                var answer = addresses.Length > 1 || checkPeer
                    ? ProbeHandshake(dialled, engineLog, alternate ? AlternateWaitMs : SwitchWaitMs, ct)
                    : null;
                if (answer == true || answer is null && !checkPeer)
                {
                    if (name is not null)
                    {
                        _reach = (address, proxy?.Port ?? legacy.Port);
                    }

                    var chosen = carrier;
                    carrier = null;
                    return chosen;
                }

                Report($"the proxy at {address} carried no handshake");
            }
            catch (TransportProxyFault ex) when (alternate && ex.Code is ("proxy-no-answer" or "proxy-unavailable"))
            {
                using var error = global::Java.Lang.Throwable.FromException(ex);
                global::Android.Util.Log.Warn("GeoVpnService", error, $"the proxy at {address} did not answer");
                fault = ex;
            }
            catch (System.OperationCanceledException ex) when (alternate && opening.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                using var error = global::Java.Lang.Throwable.FromException(ex);
                global::Android.Util.Log.Warn("GeoVpnService", error, $"opening the proxy at {address} timed out");
            }
            finally
            {
                carrier?.Dispose();
            }
        }

        if (checkPeer)
        {
            return null;
        }

        throw fault ?? new TransportProxyFault("proxy-no-answer");
    }

    private TransportCarrier StartLegacyCarrier(string config, WsEndpoint front, IPAddress address,
        string? name, string sessionId)
    {
        var targetPort = ConfigServices.EndpointPort(config);
        if (targetPort <= 0)
        {
            throw new TransportProxyFault("bad-proxy-target");
        }

        var carrier = WsCarrier.Start(front, address, targetPort, front.Offered ? ServiceToken.HeaderOf(config) : null, socket => Protect(socket.Handle.ToInt32()),
            (message, ex) => Report(ex is null ? message : $"{message}: {ex.Message}"),
            name is not null && front.Offered ? FrontAsker(config, address) : null,
            name is null ? null : () => FrontGone(sessionId));
        Report($"the tunnel is carried inside a websocket to {front.Display()}; the engine dials it on {ProxyHost}:{carrier.LocalPort}");
        return new TransportCarrier(carrier, carrier.LocalPort, carrier);
    }

    private sealed record TransportCarrier(IDisposable Lifetime, int LocalPort, WsCarrier? WebSocket = null, XHttpEngine? XHttp = null) : IDisposable
    {
        public void Dispose() => Lifetime.Dispose();
    }

    private async Task<TransportCarrier> StartSelectedCarrierAsync(string config, ResolvedTransportProxy selected, IPAddress address, CancellationToken ct)
    {
        if (selected.Record?.Proxy is not { } proxy || selected.TargetPort is < 1 or > 65535
            || string.IsNullOrWhiteSpace(selected.TargetHost))
        {
            throw new TransportProxyFault("bad-proxy");
        }

        if (proxy.Transport is not ("websocket" or "http" or "xhttp" or "quic"))
        {
            throw new TransportProxyFault("proxy-platform-unsupported");
        }

        var preparation = Stopwatch.StartNew();
        await TransportProxyProbes.EnsureTargetAsync(selected, address, ct, socket => Protect(socket.Handle.ToInt32())).ConfigureAwait(false);
        Report($"VPN startup proxy target checked at {preparation.ElapsedMilliseconds} ms");

        if (proxy.Transport == "websocket")
        {
            var front = WsEndpoint.From(selected);
            var carrier = WsCarrier.Start(front, address, selected.TargetPort,
                front.Offered ? ServiceToken.HeaderOf(config) : null,
                socket => Protect(socket.Handle.ToInt32()),
                (message, ex) => Report(ex is null ? message : $"{message}: {ex.GetType().Name}"));
            return new TransportCarrier(carrier, carrier.LocalPort, carrier);
        }

        if (proxy.Transport is "http" or "xhttp" or "quic")
        {
            using var reservation = new System.Net.Sockets.Socket(AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, ProtocolType.Udp);
            reservation.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
            var localPort = ((System.Net.IPEndPoint)reservation.LocalEndPoint!).Port;
            var profile = ProxyRuntimeProfile.Create(selected, localPort, address);
            reservation.Close();
            var carrier = XHttpEngine.Start(profile, localPort, ProtectUnderlaySocket);
            return new TransportCarrier(carrier, localPort, XHttp: carrier);
        }

        throw new TransportProxyFault("bad-transport");
    }

    private bool ProtectUnderlaySocket(int fd)
    {
        if (!Protect(fd))
        {
            return false;
        }

        var network = AndroidNetworks.Under(this);
        if (network is null)
        {
            return false;
        }

        try
        {
            using var descriptor = ParcelFileDescriptor.FromFd(fd)
                ?? throw new Java.IO.IOException("The socket descriptor is missing.");
            network.BindSocket(descriptor.FileDescriptor!);
            return true;
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "Binding the protected socket failed", ex);
            return false;
        }
    }

    private (string Network, string Host) HostKey(string host) =>
        (AndroidNetworks.Read(this).UnderKey ?? string.Empty, host.Trim('[', ']').ToLowerInvariant());

    private IPAddress[] ResolvePhysical(string host)
    {
        var key = HostKey(host);
        if (IPAddress.TryParse(key.Host, out var literal))
        {
            return [literal];
        }

        var network = AndroidNetworks.Under(this);
        var addresses = Array.Empty<IPAddress>();
        try
        {
            var resolved = (network?.GetAllByName(key.Host) ?? InetAddress.GetAllByName(key.Host)) ?? [];
            addresses = [.. resolved.Select(address => IPAddress.TryParse(address.HostAddress, out var parsed) ? parsed : null)
                .OfType<IPAddress>()
                .Distinct()];
            if (addresses.Length > 0)
            {
                _resolvedHosts[key] = addresses;
            }
        }
        catch (UnknownHostException ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("GeoVpnService", error, $"the address of {host} could not be resolved");
            addresses = _resolvedHosts.GetValueOrDefault(key) ?? [];
        }

        _answeredHosts.TryGetValue(key, out var answered);
        return [.. addresses.OrderBy(address => address.Equals(answered) ? 0 : address.AddressFamily == AddressFamily.InterNetwork ? 1 : 2)
            .DistinctBy(address => address.AddressFamily)];
    }

    private static ResolvedTransportProxy? ReadTransportProxy(Intent intent)
    {
        var payload = intent.GetStringExtra(ExtraTransportProxy);
        return payload is null ? null : System.Text.Json.JsonSerializer.Deserialize<ResolvedTransportProxy>(payload)
            ?? throw new TransportProxyFault("bad-proxy");
    }

    private static (VpnRequest? Request, bool InvalidProxy) Carried(Intent? intent)
    {
        try
        {
            return (FromIntent(intent), false);
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, true);
        }
        catch (TransportProxyFault)
        {
            return (null, true);
        }
    }

    // Asks the server of a configuration past the tunnel, at the address its front was dialled at, where its websocket
    // front stands now; null when it offers none.
    private Func<CancellationToken, Task<WsEndpoint?>>? FrontAsker(string config, System.Net.IPAddress address)
    {
        if (ConfigServices.Target(config) is not { } target)
        {
            return null;
        }

        return async ct =>
        {
            var reply = await ServerHello.AskAsync(target, (context, opening) => PastTunnelAsync(context, address, opening), TimeSpan.FromMilliseconds(FrontAskWaitMs), ct)
                .ConfigureAwait(false);

            return reply.Offer is { } offer
                ? WsEndpoint.Of(config, offer, null)
                : throw new IOException("the server did not tell where its websocket front stands");
        };
    }

    // Opens a connection to the services of a server past the tunnel, at an address known already.
    private async ValueTask<Stream> PastTunnelAsync(System.Net.Http.SocketsHttpConnectionContext context, System.Net.IPAddress known, CancellationToken ct)
    {
        var address = System.Net.IPAddress.TryParse(context.DnsEndPoint.Host, out var literal) ? literal : known;
        var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (!Protect(socket.Handle.ToInt32()))
            {
                throw new IOException("the connection to the server could not be kept out of the tunnel");
            }

            await socket.ConnectAsync(new System.Net.IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);

            return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Raises the session again without the websocket once its server offers no front any more.
    private void FrontGone(string sessionId)
    {
        var request = VpnBridge.ReadRequest();
        if (!IsCurrentSession(sessionId) || request is not { WsHost.Length: > 0 }
            || request.SessionId != sessionId || request.TransportProxy is not null)
        {
            return;
        }

        VpnBridge.UpdateRequest(current => current.SessionId == request.SessionId
            ? current with { WsHost = null, WsPort = 0, WsOffered = false } : current);
        var plain = VpnBridge.PrepareRequest();
        if (plain is null || plain.SessionId != request.SessionId)
        {
            return;
        }
        var why = $"the server of {plain.Name} offers no websocket front any more; raising the session again without the websocket";
        Report(why);
        Note("tunnel", why);
        _unattended = true;
        if (!PublishAcceptedStage(VpnStage.Connecting, sessionId, dropped: true))
        {
            return;
        }
        Dial(VpnBridge.ReadPlan(), plain, repair: true);
    }

    private (string? Config, bool? Answered) ResolveEndpoint(string config, int engineLog, CancellationToken ct, bool checkPeer = false)
    {
        var host = ConfigServices.Host(config);
        var port = ConfigServices.EndpointPort(config);
        var kept = WgConfigEditor.EnsurePersistentKeepalive(config, KeepaliveSeconds);
        if (host.Length == 0 || port <= 0)
        {
            return (kept, null);
        }

        var addresses = ResolvePhysical(host);
        for (var index = 0; index < addresses.Length; index++)
        {
            var address = addresses[index];
            var candidate = WgConfigEditor.SetEndpoint(kept, new IPEndPoint(address, port).ToString());
            var answer = addresses.Length > 1 || checkPeer
                ? ProbeHandshake(candidate, engineLog, index + 1 < addresses.Length ? AlternateWaitMs : SwitchWaitMs, ct)
                : null;
            if (answer is not false)
            {
                return (candidate, answer);
            }

            Report($"the peer at {address} did not answer the handshake");
        }

        return (null, false);
    }

    private bool? ProbeHandshake(string config, int engineLog, int waitMs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var uapi = WgQuickToUapi.Convert(WgConfigEditor.EnsurePersistentKeepalive(config, KeepaliveSeconds));
        var answered = uapi is null ? null : AwgEngine.Probe(uapi, Protect, waitMs, engineLog);
        ct.ThrowIfCancellationRequested();
        return answered;
    }

    public static (string Ip, int Prefix) SplitCidr(string cidr)
    {
        var slash = cidr.IndexOf('/');
        if (slash < 0)
        {
            return (cidr, cidr.Contains(':') ? 128 : 32);
        }

        var ip = cidr[..slash];
        return int.TryParse(cidr[(slash + 1)..], out var prefix) ? (ip, prefix) : (ip, ip.Contains(':') ? 128 : 32);
    }

    private bool StartForegroundNotification()
    {
        // A start the system refuses ends the service within seconds; failing here names the cause instead.
        try
        {
            lock (_noticeGate)
            {
                _noticeDown = false;
                _noticeText = TunnelNotice.Text(_notice, NoticeStage.Connecting, 0, 0, 0);
            }

            var notification = TunnelNotices.Compose(this, _notice, _noticeName, NoticeStage.Connecting, 0, 0, 0, _stageSince);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.UpsideDownCake)
            {
                StartForeground(TunnelNotices.TunnelId, notification, ForegroundService.TypeSpecialUse);
            }
            else
            {
                StartForeground(TunnelNotices.TunnelId, notification);
            }

            _foregroundStarted = true;
            return true;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "the foreground start was refused: " + ex);
            return false;
        }
    }

    // Puts the stage, the speed and the attempt on the notification; a line that says the same is not posted again.
    private void ShowStage()
    {
        lock (_noticeGate)
        {
            if (_noticeDown || _stage is not (VpnStage.Connecting or VpnStage.Connected))
            {
                return;
            }

            var stage = _stage == VpnStage.Connected ? NoticeStage.Connected : NoticeStage.Connecting;
            var reading = _noticeReading;
            var retry = _retry;
            var text = TunnelNotice.Text(_notice, stage, retry, reading.RxBitsPerSecond, reading.TxBitsPerSecond);
            if (string.Equals(text, _noticeText, StringComparison.Ordinal))
            {
                return;
            }

            _noticeText = text;
            TunnelNotices.Post(this, TunnelNotices.TunnelId, TunnelNotices.Compose(this, _notice, _noticeName, stage, retry,
                reading.RxBitsPerSecond, reading.TxBitsPerSecond, _stageSince));
        }
    }

    // Leaves on the shade what the tunnel went down with: taken down by the user unless the notification is brief,
    // or stopped on its own with nobody at the window to see it.
    private void LeaveNotice(VpnStage stage)
    {
        lock (_noticeGate)
        {
            _foregroundStarted = false;
            var now = Java.Lang.JavaSystem.CurrentTimeMillis();
            _noticeDown = true;
            _noticeText = string.Empty;
            if (stage == VpnStage.Disconnected && _notice.Brief)
            {
                StopForeground(StopForegroundFlags.Remove);
                return;
            }

            if (stage == VpnStage.Disconnected)
            {
                StopForeground(StopForegroundFlags.Detach);
                TunnelNotices.Post(this, TunnelNotices.TunnelId,
                    TunnelNotices.Compose(this, _notice, _noticeName, NoticeStage.Disconnected, 0, 0, 0, now));
                return;
            }

            StopForeground(StopForegroundFlags.Remove);
            if (_unattended)
            {
                TunnelNotices.Post(this, TunnelNotices.StoppedId,
                    TunnelNotices.Compose(this, _notice, _noticeName, NoticeStage.Stopped, 0, 0, 0, now));
            }
        }
    }

    // Takes the words the head handed over for the notification and for a session raised again.
    private void TakeNotice(Intent intent)
    {
        if (Words(intent.GetStringExtra(ExtraNotice)) is not { } words)
        {
            return;
        }

        lock (_noticeGate)
        {
            _notice = words;
            _noticeText = string.Empty;
        }

        VpnBridge.UpdateRequest(kept => kept with { Notice = words });

        ShowStage();
    }

    // Pushes the alarm of the guard ahead for as long as a session is wanted.
    private void PushGuard()
    {
        if (_stage is not (VpnStage.Connecting or VpnStage.Connected))
        {
            return;
        }

        TunnelGuard.Arm(this);
        _guard.PostDelayed(PushGuard, TunnelGuard.PushEveryMs);
    }

    // Reads the words of the notification the head sent along.
    private static NoticeWords? Words(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<NoticeWords>(json);
        }
        catch (System.Text.Json.JsonException ex)
        {
            global::Android.Util.Log.Warn("GeoVpnService", "the words of the notification were not read: " + ex);
            return null;
        }
    }

    private static VpnRequest? FromIntent(Intent? intent)
    {
        var config = intent?.GetStringExtra(ExtraConfig);
        if (intent is null || string.IsNullOrEmpty(config))
        {
            return null;
        }

        return new VpnRequest(
            config,
            intent.GetStringExtra(ExtraName) ?? "AmneziaGeo",
            intent.GetStringExtra(ExtraAppMode),
            intent.GetStringArrayExtra(ExtraAppList),
            intent.GetIntExtra(ExtraMtu, 0),
            intent.GetBooleanExtra(ExtraIpv6, false),
            intent.GetStringExtra(ExtraWsHost),
            intent.GetIntExtra(ExtraWsPort, 0),
            intent.GetIntExtra(ExtraEngineLog, AwgEngine.LogError),
            intent.GetIntExtra(ExtraMtuMode, 0),
            intent.GetBooleanExtra(ExtraDirectTcp, true),
            intent.GetBooleanExtra(ExtraExcludeRoutes, false),
            intent.GetStringArrayExtra(ExtraBypassApps),
            intent.GetBooleanExtra(ExtraLocalInTunnel, false),
            intent.GetBooleanExtra(ExtraWsOffered, false),
            Words(intent.GetStringExtra(ExtraNotice)),
            intent.GetIntExtra(ExtraSignalPort, 0),
            intent.GetStringArrayExtra(ExtraSignalFrom),
            intent.GetStringArrayExtra(ExtraBases),
            intent.GetBooleanExtra(ExtraHoldTraffic, true),
            intent.GetStringArrayExtra(ExtraVpnDns),
            intent.GetBooleanExtra(ExtraVpnDnsNetwork, false),
            ReadTransportProxy(intent),
            SessionId: intent.GetStringExtra(ExtraSessionId) ?? string.Empty,
            AllowSignalDisconnect: intent.GetBooleanExtra(ExtraAllowSignalDisconnect, true));
    }

    private void HandleStop(Intent intent)
    {
        if (intent.GetStringExtra(VpnBridge.ExtraCommandId) is not { } id)
        {
            Stop();
            return;
        }

        var current = DialState().Request;
        var requested = VpnBridge.ReadCommand<string[]>(id);
        if (current is null || requested is not [var name, var session]
            || current.Name != name || session.Length > 0 && current.SessionId != session)
        {
            VpnBridge.WriteCommandResult(id, "changed");
            return;
        }

        Teardown(VpnStage.Disconnected, null, sessionId: current.SessionId, withdrawn: true);
        var reply = _stage == VpnStage.Connecting ? "held" : "stopped";
        VpnBridge.WriteCommandResult(id, reply);
    }

    // The stop the user asked for: what it takes down must not come back with always-on or after a kill.
    private void Stop()
    {
        VpnBridge.ClearRequest();
        Teardown(VpnStage.Disconnected, null);
    }

    // Takes the session down on the signal of its server, the way the button of the notification does.
    private Task AskedDown(CancellationToken session)
    {
        _guard.Post(() =>
        {
            if (session.IsCancellationRequested)
            {
                return;
            }

            Note("tunnel", "the server asked this device to disconnect; the tunnel is taken down");
            Stop();
        });

        return Task.CompletedTask;
    }

    // Tells what the listener of the signal to disconnect has to say.
    private static void SignalNote(string message, Exception? ex)
    {
        if (ex is null)
        {
            Report(message);
            return;
        }

        global::Android.Util.Log.Warn("GeoVpnService", message + ": " + ex);
        Report($"{message}: {ex.Message}");
    }

    // Tells the head the stage and, on a live session, the link it was last told.
    private void Answer(Intent intent)
    {
        var shown = intent.GetBooleanExtra(VpnBridge.ExtraWindowShown, false);
        var reopened = shown && !_reportWindowShown;
        _reportWindowShown = shown;
        if (_pendingStarts > 0)
        {
            return;
        }

        if (reopened && _handle >= 0)
        {
            var handle = _handle;
            _ = Task.Run(() => WriteSessionDetails(handle, reopened: true));
        }

        Publish(_stage, _detail, _reason);
        if (_stage == VpnStage.Connected && _linkHandshake > 0)
        {
            VpnBridge.PublishLink(this, _linkHandshake, _linkReading);
        }
    }

    // Tells the head the link and keeps it for the next question.
    private void PublishLink(long handshake, LinkReading reading)
    {
        _linkHandshake = handshake;
        _linkReading = reading;
        VpnBridge.PublishLink(this, handshake, reading);
    }

    private void Teardown(
        VpnStage stage,
        string? detail,
        string? reason = null,
        string? sessionId = null,
        bool withdrawn = false)
    {
        var currentSession = DialState().Request?.SessionId;
        if (sessionId is not null && sessionId != currentSession)
        {
            return;
        }

        _preparation = null;
        if (withdrawn)
        {
            lock (_dialGate)
            {
                _dialRequest = null;
                _dialRepair = false;
            }
        }

        CancelStarts();
        VpnBridge.ClearRunningTransport(sessionId ?? currentSession);
        Interlocked.Exchange(ref _dial, null)?.Cancel();
        _linkHandshake = 0;
        _linkReading = LinkReading.Empty;
        _unvalidatedSince = 0;
        _unvalidatedNoted = false;
        Release();
        _session.Closed();
        KeepMarks();
        _guard.RemoveCallbacksAndMessages(null);
        TunnelGuard.Disarm(this);
        if (withdrawn && _hold.Active && _heldTun is not null)
        {
            _hold.Stalled();
            _noticeName = "AmneziaGeo";
            _retry = 0;
            _retryPathIssue = DialPathIssue.None;
            Publish(VpnStage.Connecting, null);
            return;
        }

        _hold.Released();
        Unhold();
        LeaveNotice(stage);
        Publish(stage, detail, reason);
        StopSelf();
    }

    private static void Exit()
    {
        global::Android.Util.Log.Info("GeoVpnService", "tunnel process exits, its memory goes back to the system");
        global::Android.OS.Process.KillProcess(global::Android.OS.Process.MyPid());
    }

    private void StartProxy(IProxyOutbound outbound)
    {
        var proxy = new LocalProxyServer(outbound, Report) { RetryTransientAcceptErrors = true };
        proxy.ListenerFailed += ProxyListenerFailed;
        _proxy = proxy;
        ApplyProxy();
    }

    // Moves the listener to the settings the head last wrote and tells it whether the ports were taken.
    private void ApplyProxy()
    {
        var proxy = _proxy;
        if (proxy is null)
        {
            return;
        }

        var options = VpnBridge.ReadProxy();
        proxy.Apply(options);
        TellProxy(proxy, true);
        if (options.Enabled && !proxy.Running)
        {
            Report($"the local proxy did not start: {proxy.Error}");
        }
    }

    private void ProxyListenerFailed(LocalProxyServer proxy)
    {
        TellProxy(proxy, true);
    }

    // Writes whether the listener stands and who holds a connection to it where the head reads them: always when
    // asked to, and otherwise when the clients changed. Tells whether it wrote.
    private bool TellProxy(LocalProxyServer proxy, bool always)
    {
        var clients = ProxyClientEntry.Gather(proxy.Peers().Select(peer => (peer.Address, peer.Since)));
        var rows = ProxyClientEntry.ToRows(clients);
        lock (_proxyGate)
        {
            if (!ReferenceEquals(proxy, _proxy) || (!always && string.Equals(rows, _proxyClients, StringComparison.Ordinal)))
            {
                return false;
            }

            _proxyClients = rows;
            VpnBridge.WriteProxyState(proxy.Running, proxy.Error, clients);
            return true;
        }
    }

    // Applies the idle window to both caches.
    // Takes the address behind a name the relay refused: the engine refuses its datagrams too, so a name in the
    // block list is not walked around over QUIC.
    private void Refuse(System.Net.IPAddress address)
    {
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || _verdicts.Length == 0)
        {
            return;
        }

        lock (_refused)
        {
            if (_refused.Count >= RefusedHeld || !_refused.Add(address.ToString()))
            {
                return;
            }
        }

        if (Interlocked.Exchange(ref _refusing, 1) == 0)
        {
            _ = Task.Run(HandRefusedAsync);
        }
    }

    private string[] Refused()
    {
        lock (_refused)
        {
            return [.. _refused];
        }
    }

    // Hands what has gathered to the engine in one go.
    private async Task HandRefusedAsync()
    {
        await Task.Delay(RefusedDelayMs).ConfigureAwait(false);
        Interlocked.Exchange(ref _refusing, 0);
        var handle = _handle;
        string[] addresses;
        lock (_refused)
        {
            addresses = [.. _refused];
        }

        if (handle < 0 || addresses.Length == 0)
        {
            return;
        }

        var spec = new StringBuilder(_verdicts);
        foreach (var address in addresses)
        {
            spec.Append('\n').Append(address).Append("/32=block");
        }

        if (AwgEngine.SetVerdicts(handle, spec.ToString()))
        {
            Report($"{addresses.Length} address(es) behind blocked names are refused to datagrams as well");
        }
    }

    private void ApplyRouteTtl()
    {
        var seconds = VpnBridge.ReadRouteTtl();
        if (seconds <= 0)
        {
            return;
        }

        _ttlSeconds = seconds;
        _relay?.SetTtl(seconds);
        var handle = _handle;
        if (handle >= 0)
        {
            AwgEngine.SetVerdictTtl(handle, seconds);
        }

        Report($"a destination unused for {seconds} s is now released and decided again on the next contact");
    }

    private void Release()
    {
        lock (_releaseGate)
        {
            _reports?.Cancel();
            _reports?.Dispose();
            _reports = null;
            _keepalive?.Cancel();
            _keepalive?.Dispose();
            _keepalive = null;
            _linkObservation?.Dispose();
            _linkObservation = null;
            _loss = null;
            _relay?.Dispose();
            _relay = null;
            lock (_proxyGate)
            {
                _proxy?.Dispose();
                _proxy = null;
                _proxyClients = string.Empty;
                VpnBridge.WriteProxyState(false, string.Empty);
            }

            VpnBridge.ClearSessions();
            _sessionsWrittenAt = 0;
            Interlocked.Exchange(ref _reportedTunnelBytes, 0);
            _shape = null;
            _excluded = [];
            _liveTun = false;
            _proxyPort = 0;
            _signal = null;
            _packages.Clear();
            _owners.Clear();
            _verdicts = string.Empty;
            lock (_refused)
            {
                _refused.Clear();
            }

            _carrier?.Dispose();
            _carrier = null;
            _xhttp?.Dispose();
            _xhttp = null;
            _xray?.Dispose();
            _xray = null;
            if (_handle >= 0)
            {
                KeepHotDirect();
                KeepLive();
                AwgEngine.TurnOff(_handle);
                _handle = -1;
            }
        }
    }
}
