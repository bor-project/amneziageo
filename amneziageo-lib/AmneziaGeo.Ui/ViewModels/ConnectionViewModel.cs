using System.Net.NetworkInformation;
using Avalonia.Media;
using Avalonia.Threading;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Home screen: the connection card (power control, status, active-config picker), the tray-icon colour, and
/// the top-center notice banner. The config catalogue lives on the shell, reached through <c>_host</c>.
/// </summary>
internal partial class ConnectionViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _host;
    private readonly IAgentConnection _connection;
    private readonly UiPreferences _prefs;
    private readonly DispatcherTimer _noticeTimer;
    private readonly DispatcherTimer _networkTimer;
    private readonly DispatcherTimer _linkTimer;
    internal LinkCardWatch? CardLinks { get; }

    // Whether the window is on the screen, a look at the link is in flight, and the agent refused the question.
    private bool _seen = true;
    private bool _looking;
    private bool _lookRefused;

    // Пока команда кнопки в полёте, состояние ведёт она, а не снимок.
    protected bool ToggleInFlight { get; set; }

    // Сколько кнопка держит своё состояние, если снимок так и не узнал о команде.
    private const long AskWait = 15000;

    // Чего кнопка ждёт от снимка после команды и до каких пор.
    private bool? _askedActive;
    private long _askedUntil;

    // The configuration a dial is heading for, until the tunnel binds it.
    private string? _dialTarget;
    private int _connectionRequest;
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(15);
    private StatusSnapshot? _disconnectSnapshot;
    private event Action<StatusSnapshot>? DisconnectSnapshotChanged;
    private CancellationTokenSource? _probeCts;
    private bool _probedOnce;
    private string? _lastNotice;
    private bool _suppressActivePush;
    private bool _suppressActiveChoice;
    // Set while an unpick is in flight: a snapshot taken before the agent heard it still names the old target.
    private bool _clearingActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    private bool _isConnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsConnectingOut))]
    [NotifyPropertyChangedFor(nameof(IsConnectingIn))]
    [NotifyPropertyChangedFor(nameof(ConnectHint))]
    [NotifyPropertyChangedFor(nameof(ShowConnectHint))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleBorderBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleForeground))]
    [NotifyPropertyChangedFor(nameof(ConnectStatusBrush))]
    [NotifyPropertyChangedFor(nameof(TrayStatusColor))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    [NotifyPropertyChangedFor(nameof(UseXrayRoutingAccent))]
    private bool _isTunnelActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    private string? _boundTarget;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectCircleBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectStatusBrush))]
    [NotifyPropertyChangedFor(nameof(UseXrayRoutingAccent))]
    private bool _connectedViaXray;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowActiveVpnText))]
    private string _activeVpnText = string.Empty;

    public bool ShowActiveVpnText => ActiveVpnText.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    [NotifyPropertyChangedFor(nameof(IsConnecting))]
    [NotifyPropertyChangedFor(nameof(IsConnectingOut))]
    [NotifyPropertyChangedFor(nameof(IsConnectingIn))]
    [NotifyPropertyChangedFor(nameof(ConnectHint))]
    [NotifyPropertyChangedFor(nameof(ShowConnectHint))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleBorderBrush))]
    [NotifyPropertyChangedFor(nameof(ConnectCircleForeground))]
    [NotifyPropertyChangedFor(nameof(ConnectStatusBrush))]
    [NotifyPropertyChangedFor(nameof(TrayStatusColor))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    [NotifyPropertyChangedFor(nameof(UseXrayRoutingAccent))]
    private string _boundStatus = ConnectionStatus.Disconnected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    private ConfigItemViewModel? _ActiveConfig;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseXrayRoutingAccent))]
    private ConfigChoice? _ActiveConfigChoice = ConfigChoice.None;

    public bool UseXrayRoutingAccent => ConnState == 2 ? ConnectedViaXray : ActiveConfigChoice?.IsXray == true;

    // False until the first snapshot lands, so the card shows a loader instead of the indeterminate button.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    private bool _isReady;

    // A measurement of every server is in flight.
    [ObservableProperty]
    private bool _probeRunning;

    [ObservableProperty]
    private bool _noticeVisible;

    [ObservableProperty]
    private string? _noticeText;

    [ObservableProperty]
    private bool _reconnectAvailable;

    // Settings changed on the live tunnel: the mark by the connect control and the section footer offer the reconnect.
    [ObservableProperty]
    private bool _restartPending;

    // What kept the last check of the update server from a release, empty while it went through.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowUpdateFault))]
    private string _updateFaultText = string.Empty;

    // When that failure began; hiding the mark holds it hidden until a new one begins.
    private string _updateSourceKey = UpdateSources.OriginKey;

    [ObservableProperty]
    private bool _hasUpdateFaultSources;

    public IAsyncRelayCommand RetryUpdateCommand => _host.General.CheckUpdateCommand;

    /// <summary>
    /// Indicates whether the update source warning is visible.
    /// </summary>
    public bool ShowUpdateFault => UpdateFaultText.Length > 0 &&
        !string.Equals(_updateSourceKey, _prefs.MuteUpdateFaultSource, StringComparison.Ordinal);

    // The last dial gave up; keeps a failed trace on the status surfaces until the next connect.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AgentStatusText))]
    private bool _connectFailed;

    // The last disconnect stalled with the tunnel still up; keeps the retry banner up until the next command.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoticeActionText))]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyPropertyChangedFor(nameof(CanDismissNotice))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    private bool _disconnectFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    private bool _reconnecting;

    // Перенос туннеля с одной конфигурации на другую: пока он идёт, каталог кнопок не отдаёт.
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectConfigCommand))]
    private bool _switchingConfig;

    // A connect request was refused because another account owns the tunnel; the banner offers a takeover.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoticeActionText))]
    private bool _takeoverPending;

    // Transient-failure retry count reported by the agent; 0 when not retrying.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRetry))]
    [NotifyPropertyChangedFor(nameof(RetryText))]
    [NotifyPropertyChangedFor(nameof(ConnectHint))]
    private int _retryAttempt;

    private string? _retryPathSelection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RetryPathErrorText))]
    [NotifyPropertyChangedFor(nameof(ShowRetryPathError))]
    private DialPathIssue _retryPathIssue;

    /// <summary>
    /// ctor
    /// </summary>
    public ConnectionViewModel(MainWindowViewModel host, IAgentConnection connection, UiPreferences prefs)
    {
        _host = host;
        _connection = connection;
        _prefs = prefs;
        _alwaysOnMode = prefs.AlwaysOnMode;
        Loc.Instance.CultureChanged += OnCultureChanged;
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            NoticeVisible = false;
        };
        _linkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LinkLossProbe.WatchedIntervalMs) };
        _linkTimer.Tick += (_, _) => _ = LookAsync();
        if (connection is ILinkSampleSource samples)
        {
            CardLinks = new LinkCardWatch(connection, samples, LinkIsRunning, ApplyLinkSample, WatchLink);
        }
        _networkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _networkTimer.Tick += (_, _) =>
        {
            _networkTimer.Stop();
            ProbeOnHomeShown();
        };
        try
        {
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            WatchesNetwork = true;
        }
        catch (Exception)
        {
            // A platform that reports no network events leaves the button and the home screen as the triggers.
        }
    }

    /// <summary>
    /// Whether the agent is asked every second what the running tunnel shows.
    /// </summary>
    public bool LinkWatched => _linkTimer.IsEnabled || CardLinks?.Watching == true;

    /// <summary>
    /// Tells whether the window is on the screen; the running tunnel is asked about only while it is.
    /// </summary>
    public void Seen(bool seen)
    {
        _seen = seen;
        WatchLink();
    }

    /// <summary>
    /// Asks the agent what the running tunnels show right now and puts the answer on their rows.
    /// </summary>
    internal async Task LookAsync()
    {
        if (_looking)
        {
            return;
        }

        _looking = true;
        try
        {
            if (await SendLookAsync() is not { } ack)
            {
                return;
            }

            if (CardLinks is { } cards && (!cards.Legacy || !_seen || !IsConnected || !cards.HasVisibleLinks))
            {
                return;
            }

            if (!ack.Ok)
            {
                _lookRefused = true;
                WatchLink();
                return;
            }

            if (Put(ack.Message))
            {
                NotifyLinkReading();
            }
        }
        finally
        {
            _looking = false;
        }
    }

    // Starts and stops the asking: a window on the screen, a tunnel up and an agent that knows the question.
    private void WatchLink()
    {
        var active = _seen && IsConnected && IsTunnelActive;
        if (CardLinks is { Legacy: false } cards)
        {
            _linkTimer.Stop();
            cards.SetActive(active);
            return;
        }

        var on = active && !_lookRefused && (CardLinks is null || CardLinks.HasVisibleLinks);
        if (on == _linkTimer.IsEnabled)
        {
            return;
        }

        if (!on)
        {
            _linkTimer.Stop();
            return;
        }

        _linkTimer.Start();
        _ = LookAsync();
    }

    // Puts the rows of an answer on the configurations they name and tells whether the row of the tunnel moved.
    private bool Put(string rows)
    {
        var bound = BoundRow;
        var moved = false;
        foreach (var line in rows.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (LinkNow.TryParse(line.TrimEnd('\r')) is not { } read)
            {
                continue;
            }

            var row = LinkRow(read.Config);
            moved |= PutReading(row, read.Now) && ReferenceEquals(row, bound);
        }

        return moved;
    }

    private ConfigItemViewModel? LinkRow(string name)
    {
        return _host.Config.Configs.FirstOrDefault(config => string.Equals(config.Name, name, StringComparison.Ordinal));
    }

    private bool LinkIsRunning(string name)
    {
        return string.Equals(name, BoundTarget, StringComparison.Ordinal)
            || LinkRow(name)?.Status == ConnectionStatus.Connected;
    }

    private void ApplyLinkSample(LinkUpdate sample)
    {
        var row = LinkRow(sample.Config);
        if (PutReading(row, sample.Now) && string.Equals(sample.Config, BoundTarget, StringComparison.Ordinal))
        {
            NotifyLinkReading();
        }
    }

    private static bool PutReading(ConfigItemViewModel? row, LinkNow now)
    {
        if (row is null || (row.LinkLossPercent == now.LossPercent && row.LinkLossStreak == now.LossStreak && row.LinkRttMs == now.RttMs))
        {
            return false;
        }

        row.LinkLossPercent = now.LossPercent;
        row.LinkLossStreak = now.LossStreak;
        row.LinkRttMs = now.RttMs;
        return true;
    }

    private void NotifyLinkReading()
    {
        OnPropertyChanged(nameof(CardProbeText));
        OnPropertyChanged(nameof(CardProbeBrush));
        OnPropertyChanged(nameof(CardLossText));
        OnPropertyChanged(nameof(CardLossBrush));
        OnPropertyChanged(nameof(LinkLossText));
    }

    // Sends the question about the link; a broken pipe leaves it unanswered.
    private async Task<IpcAck?> SendLookAsync()
    {
        try
        {
            return await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpLinkNow, []));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Следит ли главный экран за сменой адресов сети.
    /// </summary>
    public bool WatchesNetwork { get; private set; }

    /// <summary>
    /// Включает и выключает слежение за сменой адресов сети; включённое заново, оно меряет серверы главного экрана.
    /// </summary>
    public void WatchNetwork(bool on)
    {
        if (on == WatchesNetwork)
        {
            return;
        }

        try
        {
            if (on)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            }
            else
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _networkTimer.Stop();
            }
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or NetworkInformationException)
        {
            return;
        }

        WatchesNetwork = on;
        if (on && (_host.IsHome || !_probedOnce))
        {
            ProbeOnHomeShown();
        }
    }

    // An interface came up, went down, or changed address: what the table shows no longer holds. A burst of
    // events is coalesced into one measurement, and only the screen that shows the table pays for it.
    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_seen && WatchesNetwork && _host.IsHome)
            {
                _networkTimer.Stop();
                _networkTimer.Start();
            }
        });
    }

    /// <summary>
    /// Banner status text in the connection card.
    /// </summary>
    // Before the first snapshot the agent has not answered yet: the banner loads instead of reporting a break.
    public string AgentStatusText => IsConnected
        ? ConnState switch
        {
            2 => StatusLabels.Text(BoundStatus),
            1 => StatusLabels.Text(ConnectionRequested ? ConnectionStatus.Connecting : ConnectionStatus.Disconnecting),
            _ => StatusLabels.Text(ConnectFailed ? ConnectionStatus.Failed : ConnectionStatus.Disconnected),
        }
        : Loc.Instance.Get(IsReady ? "MainVm_NoAgentConnection" : "Main_RoutingLoading");

    // Disabled in the stalled-disconnect half-state (tunnel still up but Active=false): the header power toggle
    // would otherwise send connect and reverse the disconnect - the retry is offered on the banner instead (#14).
    // In always-on mode the button only leads to the system screen, so nothing about the tunnel bars it.
    public bool CanToggleConnection => AlwaysOnRouting
        ? IsConnected
        : !Reconnecting && !DisconnectFailed && IsConnected
            && BoundStatus != ConnectionStatus.Disconnecting && (ConnectionRequested || ActiveConfig?.Profile.CanConnect == true);

    protected bool ConnectionRequested => IsTunnelActive || BoundStatus == ConnectionStatus.Connecting;

    // Kept off the screen for now; the switch and everything it drives stay in place.
    private const bool AlwaysOnToggleOffered = false;

    /// <summary>
    /// Whether the always-on switch is offered on the home screen: the system screen it leads to is Android's,
    /// and a television has no room for it on the pad path.
    /// </summary>
    public static bool ShowAlwaysOnToggle => AlwaysOnToggleOffered && OperatingSystem.IsAndroid() && !UiPlatform.IsTelevision;

    // The mode bites only while the switch is on the screen: hidden, the button dials as it always did.
    private bool AlwaysOnRouting => ShowAlwaysOnToggle && AlwaysOnMode;

    /// <summary>
    /// Whether the power button leads to the system always-on screen instead of dialling. Always-on belongs to
    /// the system: no application may switch it on for itself.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanToggleConnection))]
    [NotifyCanExecuteChangedFor(nameof(ToggleConnectionCommand))]
    private bool _alwaysOnMode;

    partial void OnAlwaysOnModeChanged(bool value)
    {
        _prefs.AlwaysOnMode = value;
        _prefs.Save();
    }

    private static readonly IBrush _circleBorderGray = new SolidColorBrush(Color.FromRgb(0xD9, 0xDD, 0xE6));
    private static readonly IBrush _glyphGray = new SolidColorBrush(Color.FromRgb(0x7B, 0x81, 0x8D));
    private static readonly IBrush _textGray = new SolidColorBrush(Color.FromRgb(0x5B, 0x61, 0x6E));
    private static readonly IBrush _orange = new SolidColorBrush(Color.FromRgb(0xE0, 0x90, 0x2F));
    private static readonly IBrush _hintBrush = new SolidColorBrush(Color.FromRgb(0x9A, 0xA0, 0xAB));

    // 0 = disconnected, 1 = transitioning, 2 = connected.
    private int ConnState => BoundStatus switch
    {
        ConnectionStatus.Connected => IsTunnelActive ? 2 : 1,
        ConnectionStatus.Connecting or ConnectionStatus.Disconnecting => 1,
        _ => IsTunnelActive ? 1 : 0,
    };

    public bool IsConnecting => ConnState == 1;

    public bool IsConnectingOut => IsConnecting && ConnectionRequested;

    public bool IsConnectingIn => IsConnecting && !ConnectionRequested;

    // The row the tunnel runs on, the only one carrying live link numbers.
    private ConfigItemViewModel? BoundRow =>
        _host.Config.Configs.FirstOrDefault(c => string.Equals(c.Name, BoundTarget, StringComparison.Ordinal));

    // The running tunnel has heard nothing from its server for longer than a rekey window: up, but dead.
    public bool ServerSilent => ConnState == 2 && BoundRow is { LinkSilent: true };

    /// <summary>
    /// Whether the home screen shows the readings of the running tunnel.
    /// </summary>
    public virtual bool ShowLinkStatus => ConnState == 2 && BoundRow is not null;

    /// <summary>
    /// Whether the throughput reading stands among them.
    /// </summary>
    public bool ShowLinkSpeed => ConfigItemViewModel.SpeedShown && ShowLinkStatus;

    /// <summary>
    /// Round trip of the running tunnel, as on the card.
    /// </summary>
    public string CardProbeText => BoundRow?.ProbeText ?? string.Empty;

    /// <summary>
    /// Colour of the round trip.
    /// </summary>
    public IBrush CardProbeBrush => BoundRow?.ProbeBrush ?? _hintBrush;

    /// <summary>
    /// Receive and send rates of the running tunnel, as on the card.
    /// </summary>
    public string CardSpeedText => BoundRow?.CardSpeedText ?? string.Empty;

    /// <summary>
    /// Receive and send rates in words, for the tooltip.
    /// </summary>
    public string LinkSpeedText => BoundRow?.LinkSpeedText ?? string.Empty;

    /// <summary>
    /// Whether the running tunnel keeps re-establishing its session instead of carrying traffic.
    /// </summary>
    public bool LinkChurning => ConnState == 2 && BoundRow is { LinkChurning: true };

    /// <summary>
    /// How many sessions a minute the running tunnel burns.
    /// </summary>
    public string LinkChurnText => BoundRow?.LinkChurnText ?? string.Empty;

    /// <summary>
    /// Colour of the re-establish warning.
    /// </summary>
    public IBrush LinkChurnBrush => _orange;

    private (string? Key, string? Product) _protectionWarning;

    private const string GatewayLoopWarning = "Main_ProtectionGatewayLoop";

    public bool ShowProtectionWarning => _protectionWarning.Key is not null;

    public bool ShowNetworkRepairLink => _protectionWarning.Key == GatewayLoopWarning && _host.General.CanRepairNetwork;

    public string ProtectionWarningText => _protectionWarning switch
    {
        ({ } key, { } product) => Loc.Instance.Get(key, product),
        ({ } key, null) => Loc.Instance.Get(key),
        _ => string.Empty,
    };

    private string? _dnsFailureReason;
    private string? _dnsConflictProcess;

    // Whether the system probe failed to reach the name proxy.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNamesUnrouted))]
    [NotifyPropertyChangedFor(nameof(ConnectStatusBrush))]
    [NotifyPropertyChangedFor(nameof(TrayStatusColor))]
    private bool _namesUnrouted;

    /// <summary>
    /// Whether names on this machine are resolved past the running tunnel's name proxy.
    /// </summary>
    public bool ShowNamesUnrouted => ConnState == 2 && NamesUnrouted;

    /// <summary>
    /// Describes the DNS check failure.
    /// </summary>
    public string NamesUnroutedText => _dnsFailureReason switch
    {
        "port-in-use" when DnsConflict.HasProgramName(_dnsConflictProcess) =>
            Loc.Instance.Get("Main_DnsPortInUseBy", _dnsConflictProcess),
        "port-in-use" => Loc.Instance.Get("Main_DnsPortInUse"),
        "proxy-no-response" => Loc.Instance.Get("Main_DnsProxyNoResponse"),
        "system-resolver" => Loc.Instance.Get("Main_DnsSystemResolver"),
        _ => Loc.Instance.Get("Main_NamesUnrouted"),
    };

    /// <summary>
    /// Colour of the silent-resolver warning.
    /// </summary>
    public IBrush NamesUnroutedBrush => _orange;

    /// <summary>
    /// Whether the subscription of some config waits for an update nobody skipped.
    /// </summary>
    public bool ShowConfigUpdate => _host.Config.Configs.Any(row => row.SubscriptionStale
        && ConfigUpdateSkips.Waits(_prefs.SkippedConfigUpdates, row.Subscription, _host.Config.OfferedRevision(row.Subscription)));

    /// <summary>
    /// Warning that a configuration update is available.
    /// </summary>
    public string ConfigUpdateText => Loc.Instance.Get("Main_ConfigUpdateAvailable");

    /// <summary>
    /// Colour of the update warning.
    /// </summary>
    public IBrush ConfigUpdateBrush => _orange;

    /// <summary>
    /// The share of the running tunnel's own probes that never came back, as on the card.
    /// </summary>
    public string CardLossText => BoundRow?.CardLossText ?? string.Empty;

    /// <summary>
    /// Colour of the loss: muted while the link is clean, the warning colour once it drops enough to be felt.
    /// </summary>
    public IBrush CardLossBrush => BoundRow?.CardLossBrush ?? _hintBrush;

    /// <summary>
    /// The share of those probes in words, for the tooltip.
    /// </summary>
    public string LinkLossText => BoundRow?.LinkLossText ?? string.Empty;

    public string ConnectHint => ServerSilent
        ? Loc.Instance.Get("MainVm_ConnectHintServerSilent")
        : ConnState switch
    {
        1 when !IsTunnelActive => StatusLabels.Text(ConnectionStatus.Disconnecting),
        1 => Loc.Instance.Get(ShowRetry ? "MainVm_ConnectHintRetrying" : "MainVm_ConnectHintConnecting"),
        2 => Loc.Instance.Get("MainVm_ConnectHintClickToDisconnect"),
        _ when ActiveConfig is null => Loc.Instance.Get("MainVm_ConnectHintSelectConfig"),
        _ when ActiveConfig.Profile.ConnectRestriction is { } reason => reason,
        _ => Loc.Instance.Get("MainVm_ConnectHintClickToConnect"),
    };

    /// <summary>
    /// Whether a hint stands under the status; the connect and disconnect prompts and a tunnel going down do not.
    /// </summary>
    public bool ShowConnectHint => ServerSilent || (ConnState == 1 && IsTunnelActive) || (ConnState == 0 && ActiveConfig is null);

    // A stalled connect is retrying (more than one attempt made).
    public bool ShowRetry => RetryAttempt >= 1;

    // "Attempt N" label; N counts the attempt now in flight (retries past the first).
    public string RetryText => AttemptText(RetryAttempt);

    internal static string AttemptText(int failures) =>
        failures > 0 ? Loc.Instance.Get("MainVm_ConnectAttempt", failures + 1) : string.Empty;

    public bool ShowRetryPathError => !ShowProtectionWarning && RetryPathIssue != DialPathIssue.None;

    public string RetryPathErrorText => PathErrorText(RetryPathIssue);

    internal static string PathErrorText(DialPathIssue issue) => issue switch
    {
        DialPathIssue.Server => Loc.Instance.Get("MainVm_ConnectServerNoReply"),
        DialPathIssue.Proxy => Loc.Instance.Get("MainVm_ConnectProxyNoReply"),
        _ => string.Empty,
    };

    // The notice banner's action label: retry a stalled disconnect (#14), else reconnect / retry a failed connect.
    public string NoticeActionText => TakeoverPending
        ? Loc.Instance.Get("Main_TakeoverButton")
        : DisconnectFailed
            ? Loc.Instance.Get("Main_RetryDisconnectButton")
            : Loc.Instance.Get("Main_ReconnectButton");

    // The stalled-disconnect banner has no dismiss affordance: its toggle is disabled, so dismissing would strand
    // the user with no in-window retry. It clears on its own once the disconnect completes (#14).
    public bool CanDismissNotice => !DisconnectFailed;

    private ProfilePresentation ConnectedProfile => ProfilePresentation.Select(ConnectedViaXray);

    public IBrush ConnectCircleBrush => ConnState == 2 && !ServerSilent ? ConnectedProfile.ConnectedBrush : Brushes.White;

    public IBrush ConnectCircleBorderBrush => ServerSilent ? _orange : ConnState switch
    {
        2 => Brushes.Transparent,
        1 => _orange,
        _ => _circleBorderGray,
    };

    public IBrush ConnectCircleForeground => ServerSilent ? _orange : ConnState switch
    {
        2 => Brushes.White,
        1 => _orange,
        _ => _glyphGray,
    };

    public IBrush ConnectStatusBrush => ServerSilent || ShowNamesUnrouted || ShowProtectionWarning ? _orange : ConnState switch
    {
        2 => ConnectedProfile.ConnectedStatusBrush,
        1 => _orange,
        _ => _textGray,
    };

    public IBrush ConnectHintBrush => _hintBrush;

    public Color TrayStatusColor => ServerSilent || ShowNamesUnrouted || ShowProtectionWarning ? Color.FromRgb(0xE0, 0x90, 0x2F) : ConnState switch
    {
        2 => Color.FromRgb(0x2A, 0x6F, 0xDB),
        1 => Color.FromRgb(0xE0, 0x90, 0x2F),
        _ => Color.FromRgb(0x7B, 0x81, 0x8D),
    };

    private void OnCultureChanged()
    {
        // Re-raise the localized connection labels on a language change.
        OnPropertyChanged(string.Empty);
    }

    /// <summary>
    /// Marks the agent connection live (its first snapshot follows).
    /// </summary>
    public void SetConnected()
    {
        IsConnected = true;
    }

    /// <summary>
    /// Tears down the connection card on disconnect: clears the live state, the active config, and the notice.
    /// </summary>
    public void Reset()
    {
        _disconnectSnapshot = null;
        IsConnected = false;
        BoundStatus = ConnectionStatus.Disconnected;
        // The catalogue rows were dropped by Config.Reset, so the combo re-mirrors to «- не выбрано -» and
        // connect re-gates until the next reconnect snapshot.
        ActiveConfig = null;
        BoundTarget = null;
        ActiveVpnText = string.Empty;
        _probeCts?.Cancel();
        _probedOnce = false;
        ProbeRunning = false;
        _noticeTimer.Stop();
        _lastNotice = null;
        NoticeVisible = false;
        NoticeText = null;
        ReconnectAvailable = false;
        RestartPending = false;
        SetDialTarget(null);
        _retryPathSelection = null;
        RetryPathIssue = DialPathIssue.None;
        ConnectFailed = false;
        DisconnectFailed = false;
        TakeoverPending = false;
        ApplyDnsWarning(null);
        ApplyProtectionWarning(null);
    }

    /// <summary>
    /// Шторка оболочки: знак предлагает в ней переподключиться.
    /// </summary>
    public ActionSheetViewModel Sheet => _host.Sheet;

    protected virtual string ReadActiveVpn(StatusSnapshot snapshot)
    {
        if (snapshot.MultiServer || snapshot.BoundStatus != ConnectionStatus.Connected)
        {
            return string.Empty;
        }

        var active = snapshot.Configs.FirstOrDefault(entry => entry.Name == snapshot.BoundTarget);
        return active?.ActiveVpnNode?.DisplayAddress ?? string.Empty;
    }

    /// <summary>
    /// Applies the connection state, active-config matching, and top-center notice from the snapshot. Runs
    /// after the config catalogue is reconciled, so the matching reads the fresh rows.
    /// </summary>
    public virtual void Apply(StatusSnapshot snapshot)
    {
        _disconnectSnapshot = snapshot;
        DisconnectSnapshotChanged?.Invoke(snapshot);
        // First snapshot: the card leaves the loading state for the real connection UI.
        IsReady = true;
        BoundTarget = snapshot.BoundTarget;
        var carrier = snapshot.MultiServer && snapshot.Fleet?.Carrier is { Length: > 0 } fleetCarrier
            ? fleetCarrier : snapshot.BoundTarget;
        ConnectedViaXray = snapshot.Configs.Any(entry => entry.Name == carrier && entry.IsXray);
        BoundStatus = snapshot.BoundStatus;
        ActiveVpnText = ReadActiveVpn(snapshot);
        RetryAttempt = _host.ShowHomeFleet ? 0 : snapshot.RetryAttempt;
        RestartPending = snapshot.RestartRequired;
        ApplyDnsWarning(snapshot);
        ApplyUpdateFault(snapshot);
        if (!ToggleInFlight && KnowsAsked(snapshot.Active))
        {
            IsTunnelActive = snapshot.Active;
        }

        CardLinks?.Refresh();
        ApplySelection(snapshot);
        ApplyRetryPath(snapshot);
        ApplyProtectionWarning(snapshot);

        if (!_probedOnce)
        {
            ProbeOnHomeShown();
        }

        // Owning the tunnel clears a pending takeover prompt; while it stands, keep it across snapshots.
        if (snapshot.Active)
        {
            TakeoverPending = false;
        }

        if (TakeoverPending)
        {
            return;
        }

        // The dial is over once the tunnel carries its target, the dial fails, or the tunnel goes down.
        if (_dialTarget is not null
            && (!snapshot.Active || snapshot.ConnectFailed
                || string.Equals(snapshot.BoundTarget, _dialTarget, StringComparison.Ordinal)))
        {
            SetDialTarget(null);
        }

        // Top-center notice (auto-hides after 5s, dismissable): a different config is selected while a
        // tunnel is up (reconnect to apply - no auto-switch) or a connect failure. Shown once per distinct
        // notice, not re-armed while the same one holds.
        string? notice = null;
        var reconnect = false;
        if (snapshot.ConnectFailed && (!ShowProtectionWarning || KeptOnAnother(snapshot)))
        {
            notice = ConnectFailureNotice(snapshot);
            // Offer a retry from the banner: the failed dial left the tunnel down, so reconnect just re-dials (#11).
            // A tunnel kept on the configuration before it has nothing to re-dial.
            reconnect = !KeptOnAnother(snapshot);
        }
        else if (snapshot.DisconnectFailed)
        {
            // The teardown stalled with the tunnel still up: keep a banner with a retry-disconnect action (#14).
            notice = Loc.Instance.Get("MainVm_NoticeDisconnectFailed");
            reconnect = true;
        }
        else if (snapshot.Active && !ToggleInFlight && _dialTarget is null
            && string.Equals(snapshot.BoundStatus, ConnectionStatus.Connected, StringComparison.Ordinal)
            && SelectedDiffersFromBound(snapshot))
        {
            // A different config is selected on the live tunnel: reuse the reconnect banner so its action applies
            // the switch (Reconnect dials the newly selected ActiveConfig).
            // A switch names the new target while the old one still runs, so the banner waits for the tunnel to
            // carry it rather than blinking through every switch.
            notice = Loc.Instance.Get("MainVm_NoticeConfigSelected", snapshot.SelectedTarget);
            reconnect = true;
        }

        // The keepalive age arrived with the rows, so re-colour the connect control from it.
        NotifyServerSilentChanged();
        OnPropertyChanged(nameof(ShowConfigUpdate));

        ConnectFailed = snapshot.ConnectFailed;
        DisconnectFailed = snapshot.DisconnectFailed;
        ReconnectAvailable = reconnect;
        // A failed dial (or a stalled disconnect) keeps its banner up until the next command, like the reconnect
        // banner, so a boot auto-connect failure with no window is not lost once the tray balloon fades.
        ShowNotice(notice, snapshot.ConnectFailed || snapshot.DisconnectFailed);

        // Снимок принёс новые строки каталога: круги на них встают по состоянию кнопки.
        PushCardPower();
    }

    // Matches the agent's selected target against the config rows. Skipped while an unpick is in flight: that
    // snapshot predates the command and would put the config the user just dropped straight back.
    private void ApplySelection(StatusSnapshot snapshot)
    {
        if (_clearingActive)
        {
            return;
        }

        var selected = snapshot.SelectedTarget ?? snapshot.BoundTarget;

        // Mirror the agent's selected target into the connection-card config combo without echoing a select
        // back. Prefer the agent's active/selected target; fall back to the last config the user had
        // chosen (restored from prefs) so the window opens on it with connect still gated until present.
        _suppressActivePush = true;
        var active = _host.Config.Configs.FirstOrDefault(b => string.Equals(b.Name, selected, StringComparison.Ordinal));
        if (active is null && !string.IsNullOrEmpty(_prefs.LastConfig))
        {
            active = _host.Config.Configs.FirstOrDefault(b => string.Equals(b.Name, _prefs.LastConfig, StringComparison.Ordinal));
        }

        // The selected config lost its row (deleted here or elsewhere).
        var selectionLost = active is null && ActiveConfig is not null && !_host.Config.Configs.Contains(ActiveConfig);
        if (active is not null)
        {
            ActiveConfig = active;
        }
        else if (selectionLost)
        {
            ActiveConfig = null;
        }
        _suppressActivePush = false;

        // Deleting the selected config hands the selection to the next remaining one. Nothing else picks a
        // config here: leaving none selected is the user's choice, and re-picking would undo it every snapshot.
        // Set outside the echo-suppression so it persists like a manual pick.
        if (ActiveConfig is null && selectionLost && _host.Config.Configs.FirstOrDefault() is { } fallback)
        {
            ActiveConfig = fallback;
        }

        // A rename moves the selection under the UI, and the assignment above is echo-suppressed, so the
        // preference that restores it on the next start would keep the old name and open with none selected.
        SyncActiveConfigChoice();
        if (ActiveConfig is { } current && !string.Equals(_prefs.LastConfig, current.Name, StringComparison.Ordinal))
        {
            _prefs.LastConfig = current.Name;
            _prefs.Save();
        }
    }

    private void ApplyRetryPath(StatusSnapshot snapshot)
    {
        var selected = snapshot.SelectedTarget ?? snapshot.BoundTarget;
        if (_retryPathSelection == selected)
        {
            _retryPathSelection = null;
        }

        RetryPathIssue = !_clearingActive && _retryPathSelection is null && ActiveConfig is { } config
            && RetryAttempt >= DialPathProbe.FailedAttempts
            && string.Equals(snapshot.RetryPathTarget, config.Name, StringComparison.Ordinal)
            ? snapshot.RetryPathIssue : DialPathIssue.None;
    }

    private void ApplyProtectionWarning(StatusSnapshot? snapshot)
    {
        var warning = default((string? Key, string? Product));
        if (snapshot is not null && !_clearingActive && _retryPathSelection is null && _askedActive != false
            && (!ToggleInFlight || IsTunnelActive) && ActiveConfig is { } config
            && string.Equals(snapshot.ProtectionTarget, config.Name, StringComparison.Ordinal)
            && snapshot.BoundStatus != ConnectionStatus.Disconnecting
            && (snapshot.Active || snapshot.ConnectFailed || snapshot.BoundStatus == ConnectionStatus.Connecting || snapshot.RetryAttempt > 0))
        {
            var product = string.IsNullOrWhiteSpace(snapshot.ProtectionProduct) ? null : snapshot.ProtectionProduct;
            warning = snapshot.ProtectionIssue switch
            {
                ProtectionIssue.LaunchDenied when product is not null => ("Main_ProtectionLaunchDeniedBy", product),
                ProtectionIssue.LaunchDenied => ("Main_ProtectionLaunchDenied", null),
                ProtectionIssue.NetworkDenied when product is not null => ("Main_ProtectionNetworkDeniedBy", product),
                ProtectionIssue.NetworkDenied => ("Main_ProtectionNetworkDenied", null),
                ProtectionIssue.GatewayDenied when product is not null => ("Main_ProtectionGatewayDeniedBy", product),
                ProtectionIssue.GatewayDenied => ("Main_ProtectionGatewayDenied", null),
                ProtectionIssue.GatewayOverload => ("Main_ProtectionGatewayOverload", null),
                ProtectionIssue.GatewayLoop when snapshot.Active => (GatewayLoopWarning, null),
                ProtectionIssue.InterferenceSuspected => ("Main_ProtectionInterferenceSuspected", null),
                _ => default,
            };
        }

        if (SetProperty(ref _protectionWarning, warning, nameof(ProtectionWarningText)))
        {
            OnPropertyChanged(nameof(ShowProtectionWarning));
            OnPropertyChanged(nameof(ShowNetworkRepairLink));
            OnPropertyChanged(nameof(ShowRetryPathError));
            OnPropertyChanged(nameof(ConnectStatusBrush));
            OnPropertyChanged(nameof(TrayStatusColor));
        }
    }

    private void ApplyDnsWarning(StatusSnapshot? snapshot)
    {
        var reason = snapshot?.DnsFailureReason;
        var process = snapshot?.DnsConflictProcess;
        if (_dnsFailureReason != reason || _dnsConflictProcess != process)
        {
            _dnsFailureReason = reason;
            _dnsConflictProcess = process;
            OnPropertyChanged(nameof(NamesUnroutedText));
        }

        NamesUnrouted = snapshot?.DnsUnreachable == true;
    }

    // Re-raise everything the silent-server verdict feeds.
    private void NotifyServerSilentChanged()
    {
        OnPropertyChanged(nameof(ServerSilent));
        OnPropertyChanged(nameof(ShowLinkStatus));
        OnPropertyChanged(nameof(ShowLinkSpeed));
        OnPropertyChanged(nameof(CardProbeText));
        OnPropertyChanged(nameof(CardProbeBrush));
        OnPropertyChanged(nameof(CardSpeedText));
        OnPropertyChanged(nameof(LinkSpeedText));
        OnPropertyChanged(nameof(LinkChurning));
        OnPropertyChanged(nameof(LinkChurnText));
        OnPropertyChanged(nameof(ShowNamesUnrouted));
        OnPropertyChanged(nameof(CardLossText));
        OnPropertyChanged(nameof(CardLossBrush));
        OnPropertyChanged(nameof(LinkLossText));
        OnPropertyChanged(nameof(ConnectHint));
        OnPropertyChanged(nameof(ShowConnectHint));
        OnPropertyChanged(nameof(ConnectCircleBrush));
        OnPropertyChanged(nameof(ConnectCircleBorderBrush));
        OnPropertyChanged(nameof(ConnectCircleForeground));
        OnPropertyChanged(nameof(ConnectStatusBrush));
        OnPropertyChanged(nameof(TrayStatusColor));
    }

    partial void OnRestartPendingChanged(bool value)
    {
        _host.NotifyRestartPendingChanged(value);
    }

    // The config section offers its connect link only while nothing runs. Рамка, уведённая при живом
    // туннеле, возвращается к цели, как только он лёг: она снова показывает, что поднимет подключение.
    partial void OnIsTunnelActiveChanged(bool value)
    {
        WatchLink();
        _host.Config.NotifyActiveConfigChanged();
        PushCardPower();
        if (!value)
        {
            _host.Config.FollowActiveCard(ActiveConfig?.Name);
        }
    }

    partial void OnIsConnectedChanged(bool value)
    {
        _lookRefused &= !value;
        if (!value)
        {
            CardLinks?.Reset();
        }

        WatchLink();
        _host.Config.NotifyActiveConfigChanged();
    }

    partial void OnBoundStatusChanged(string value)
    {
        PushCardPower();
    }

    partial void OnBoundTargetChanged(string? value)
    {
        PushCardPower();
    }

    // Ставит состояние подключения на карточки: цель носит состояние кнопки в шапке, остальные выключены.
    protected virtual void PushCardPower()
    {
        // Пока агент не назвал цель, её держит выбранная конфигурация.
        var target = _dialTarget ?? BoundTarget ?? (ConnState == 0 ? null : ActiveConfig?.Name);
        foreach (var row in _host.Config.Configs)
        {
            row.Status = string.Equals(row.Name, target, StringComparison.Ordinal)
                ? CardStatus
                : ConnectionStatus.Disconnected;
        }
    }

    // Состояние цели словами: то же, что показывает кнопка в шапке.
    private string CardStatus => ConnState switch
    {
        2 => ConnectionStatus.Connected,
        1 => ConnectionRequested ? ConnectionStatus.Connecting : ConnectionStatus.Disconnecting,
        _ => ConnectionStatus.Disconnected,
    };

    // Отмечает набираемую конфигурацию: состояние носит она, пока туннель не встал на неё.
    private void SetDialTarget(string? name)
    {
        _dialTarget = name;
        PushCardPower();
    }

    partial void OnActiveConfigChanged(ConfigItemViewModel? oldValue, ConfigItemViewModel? newValue)
    {
        RetryPathIssue = DialPathIssue.None;
        ApplyProtectionWarning(null);
        if (!_suppressActivePush)
        {
            _retryPathSelection = newValue?.Name;
        }

        if (oldValue is not null)
        {
            oldValue.IsSelected = false;
        }

        if (newValue is not null)
        {
            newValue.IsSelected = true;
        }

        SyncActiveConfigChoice();
        NotifyCanToggleConnection();
        _host.Config.NotifyActiveConfigChanged();
        _host.Config.FollowActiveCard(newValue?.Name);
        PushCardPower();

        if (_suppressActivePush || newValue is null)
        {
            return;
        }

        _ = SelectConfigAsync(newValue.Name);
        _prefs.LastConfig = newValue.Name;
        _prefs.Save();
    }

    private void NotifyCanToggleConnection()
    {
        OnPropertyChanged(nameof(CanToggleConnection));
        OnPropertyChanged(nameof(ConnectHint));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
    }

    // Едет ли живой туннель за выбором сервера.
    protected virtual bool MovesWithSelection => true;

    // Переносит живой туннель на выбранный сервер.
    protected virtual Task MoveTunnelAsync(ConfigItemViewModel row) => ConnectConfig(row);

    partial void OnActiveConfigChoiceChanged(ConfigChoice? value)
    {
        if (_suppressActiveChoice || value is null)
        {
            return;
        }

        if (!value.IsReal)
        {
            _ = ClearActiveConfigAsync();
            return;
        }

        var row = _host.Config.Configs.FirstOrDefault(b => string.Equals(b.Name, value.Name, StringComparison.Ordinal));
        if (row is null)
        {
            return;
        }

        if (IsTunnelActive && !row.Profile.CanConnect)
        {
            SyncActiveConfigChoice();
            return;
        }

        // Живой туннель едет за выбором: смена сервера на главной переносит его так же, как кнопка карточки.
        if (MovesWithSelection && IsTunnelActive && !string.Equals(BoundTarget, row.Name, StringComparison.Ordinal))
        {
            _ = MoveTunnelAsync(row);
            return;
        }

        ActiveConfig = row;
    }

    /// <summary>
    /// Делает конфигурацию используемой: живой туннель переезжает на неё, иначе меняется только цель.
    /// </summary>
    internal Task UseConfigAsync(ConfigItemViewModel row)
    {
        if (IsTunnelActive && !row.Profile.CanConnect)
        {
            return Task.CompletedTask;
        }

        if (MovesWithSelection && IsTunnelActive && !string.Equals(BoundTarget, row.Name, StringComparison.Ordinal))
        {
            return MoveTunnelAsync(row);
        }

        ActiveConfig = row;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Leaves no configuration selected. A live tunnel is bound to the one being unpicked, so it goes down
    /// first; a refused disconnect keeps the selection. The agent is told before the card, so a snapshot still
    /// carrying the old target cannot put it back.
    /// </summary>
    internal async Task ClearActiveConfigAsync()
    {
        if (_clearingActive)
        {
            return;
        }

        _clearingActive = true;
        RetryPathIssue = DialPathIssue.None;
        ApplyProtectionWarning(null);
        try
        {
            if (IsTunnelActive && !await DisconnectAsync())
            {
                SyncActiveConfigChoice();
                return;
            }

            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [string.Empty]));
            _suppressActivePush = true;
            ActiveConfig = null;
            _suppressActivePush = false;
            _prefs.LastConfig = string.Empty;
            _prefs.Save();
        }
        finally
        {
            _clearingActive = false;
        }
    }

    /// <summary>
    /// Takes the tunnel down when it carries this configuration, so the agent lets it be removed; reports
    /// whether the configuration is free.
    /// </summary>
    internal virtual async Task<bool> EnsureDisconnectedAsync(string name)
    {
        // Only the configuration the tunnel is bound to: a merely selected one is dropped without touching a
        // tunnel that runs on another.
        if (!IsTunnelActive || !string.Equals(BoundTarget, name, StringComparison.Ordinal))
        {
            return true;
        }

        if (!await DisconnectAsync())
        {
            return false;
        }

        return await WaitForDisconnectAsync(name, fleetMember: false);
    }

    /// <summary>
    /// Moves the selection off a configuration about to be removed: it lands on the neighbour in the list, and
    /// on none when that was the last one left. The agent is told first, so a snapshot still carrying the old
    /// target cannot put it back. Names what the selection landed on.
    /// </summary>
    internal async Task<string?> MoveSelectionOffAsync(string name)
    {
        if (!string.Equals(ActiveConfig?.Name, name, StringComparison.Ordinal))
        {
            return null;
        }

        var next = NeighbourOf(name);
        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [next?.Name ?? string.Empty]));
        _suppressActivePush = true;
        ActiveConfig = next;
        _suppressActivePush = false;
        _prefs.LastConfig = next?.Name ?? string.Empty;
        _prefs.Save();
        return next?.Name;
    }

    // Сосед по списку: следующая карточка, а у последней - предыдущая.
    private ConfigItemViewModel? NeighbourOf(string name)
    {
        var rows = _host.Config.Configs;
        for (var at = 0; at < rows.Count; at++)
        {
            if (!string.Equals(rows[at].Name, name, StringComparison.Ordinal))
            {
                continue;
            }

            return at + 1 < rows.Count ? rows[at + 1] : at > 0 ? rows[at - 1] : null;
        }

        return rows.FirstOrDefault(c => !string.Equals(c.Name, name, StringComparison.Ordinal));
    }

    /// <summary>
    /// Hands the selection to a configuration added into an empty catalogue: there is nothing else to pick, and
    /// its row only arrives with the next snapshot, so the agent is told by name.
    /// </summary>
    internal async Task AdoptFirstConfigAsync(string name)
    {
        if (ActiveConfig is not null)
        {
            return;
        }

        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [name]));
        _prefs.LastConfig = name;
        _prefs.Save();
    }

    /// <summary>
    /// Ждёт ли кнопка, пока о её команде узнает снимок. Машине с одним туннелем это не нужно, и она остаётся
    /// на прежнем поведении.
    /// </summary>
    protected virtual bool KeepsAsked => false;

    // Ставит состояние кнопки наперёд и ждёт, пока о команде узнает снимок: снятый до неё вернул бы шапку
    // к прежнему виду, и она мигнула бы.
    protected void AskActive(bool active)
    {
        ApplyProtectionWarning(null);
        _askedActive = KeepsAsked ? active : null;
        _askedUntil = Environment.TickCount64 + AskWait;
        IsTunnelActive = active;
    }

    // Обрывает ожидание и ставит названное состояние.
    protected void SettleActive(bool active)
    {
        _askedActive = null;
        IsTunnelActive = active;
    }

    // Узнал ли снимок о команде кнопки, либо ждать больше нечего.
    private bool KnowsAsked(bool active)
    {
        if (_askedActive is not { } asked)
        {
            return true;
        }

        if (asked != active && Environment.TickCount64 < _askedUntil)
        {
            return false;
        }

        _askedActive = null;
        return true;
    }

    // Takes the tunnel down and reports whether it went. Optimistic state mirrors ToggleConnection so the
    // header power control does not flicker while the command is in flight.
    private async Task<bool> DisconnectAsync()
    {
        _connectionRequest++;
        AskActive(false);
        BoundStatus = ConnectionStatus.Disconnecting;
        ToggleInFlight = true;
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConnection, ["disconnect"]));
            if (!ack.Ok)
            {
                SettleActive(true);
            }

            return ack.Ok;
        }
        finally
        {
            ToggleInFlight = false;
        }
    }

    // Mirror the connection card's active config into its combo without echoing the pick back. Called by the
    // config screen after its snapshot reconcile, so the choice tracks a renamed/removed active config.
    public void SyncActiveConfigChoice()
    {
        _suppressActiveChoice = true;
        ActiveConfigChoice = ActiveConfig is null
            ? ConfigChoice.None
            : _host.Config.HomeConfigOptions.FirstOrDefault(o => o.IsReal && string.Equals(o.Name, ActiveConfig.Name, StringComparison.Ordinal)) ?? ConfigChoice.None;
        _suppressActiveChoice = false;
    }

    /// <summary>
    /// Ведёт кнопку карточки: со своей конфигурации туннель снимается, на чужой поднимается. Занятый туннель
    /// уходит целиком перед сменой цели там, где агент поднимать новую поверх живой не умеет; где умеет, туннель
    /// переносит агент.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDialConfig), AllowConcurrentExecutions = true)]
    protected virtual async Task ConnectConfig(ConfigItemViewModel? item)
    {
        if (item is null || !item.Profile.CanConnect)
        {
            return;
        }

        if (IsLiveConfig(item))
        {
            ActiveConfig = item;
            await ToggleConfigConnectionAsync(item.Name, false);
            return;
        }

        if (SwitchingConfig)
        {
            return;
        }

        SwitchingConfig = true;
        try
        {
            // Снос не удался: цель остаётся прежней, иначе выбор уехал бы на конфигурацию, которую поднять
            // всё равно не вышло.
            if (ConnState != 0 && !UiPlatform.AgentMovesTunnel && !await StopTunnelAsync())
            {
                return;
            }

            ActiveConfig = item;
            await ToggleConfigConnectionAsync(item.Name, true);
        }
        finally
        {
            SwitchingConfig = false;
        }
    }

    // Стоит ли туннель на этой конфигурации.
    private bool IsLiveConfig(ConfigItemViewModel item) =>
        ConnectionRequested
        && string.Equals(_dialTarget ?? BoundTarget ?? ActiveConfig?.Name, item.Name, StringComparison.Ordinal);

    /// <summary>
    /// Reconnects a live configuration after a transport edit: the setting reaches the tunnel only on a fresh dial.
    /// </summary>
    public virtual async Task ReconnectLiveAsync(ConfigItemViewModel item)
    {
        // Занятый переход, зависший снос и предложенный перехват ведут туннель сами.
        if (!IsLiveConfig(item) || Reconnecting || DisconnectFailed || TakeoverPending)
        {
            return;
        }

        await ReconnectCommand.ExecuteAsync(null);
    }

    // Кнопка карточки: её запирают отсутствие агента, зависший снос и идущий перенос. Свой туннель карточка
    // снимает и посреди подъёма, чужой берёт только с закончившегося перехода.
    protected virtual bool CanDialConfig(ConfigItemViewModel? item) => item?.Profile.CanConnect == true
        && IsConnected
        && !Reconnecting
        && !DisconnectFailed
        && (!SwitchingConfig || IsLiveConfig(item))
        && (IsLiveConfig(item) || ConnState != 1);

    /// <summary>
    /// Re-measures every server when the home screen is shown again; a run already in flight is left alone.
    /// </summary>
    public void ProbeOnHomeShown()
    {
        if (_seen && !ProbeRunning && _host.HasConfigs)
        {
            _probedOnce = true;
            ProbeAllCommand.Execute(null);
        }
    }

    // Measures every configuration and asks their servers again what they offer.
    [RelayCommand]
    private void CheckAll()
    {
        ProbeAll();
        _ = AskServersAsync();
    }

    /// <summary>
    /// Re-reads the update warning against the revisions the subscriptions name.
    /// </summary>
    public void NotifyConfigUpdate() => OnPropertyChanged(nameof(ShowConfigUpdate));

    // Reads every subscription again when the update is chosen under the warning.
    [RelayCommand]
    private Task UpdateConfigs() => _host.Config.RefreshAllSubscriptionsCommand.ExecuteAsync(null);

    [RelayCommand]
    private void MuteUpdateFault()
    {
        SetUpdateFaultMute(_updateSourceKey);
    }

    internal void ClearUpdateFaultMute() => SetUpdateFaultMute(string.Empty);

    private void SetUpdateFaultMute(string source)
    {
        if (string.Equals(_prefs.MuteUpdateFaultSource, source, StringComparison.Ordinal))
        {
            return;
        }

        _prefs.MuteUpdateFaultSource = source;
        _prefs.Save();
        OnPropertyChanged(nameof(ShowUpdateFault));
    }

    [RelayCommand]
    private void OpenUpdateSources() => _host.ShowUpdateSources();

    private void ApplyUpdateFault(StatusSnapshot snapshot)
    {
        HasUpdateFaultSources = snapshot.UpdateSources is { Count: > 0 };
        var source = snapshot.UpdateSource.Length > 0 ? snapshot.UpdateSource : _updateSourceKey;
        var sourceChanged = !string.Equals(_updateSourceKey, source, StringComparison.Ordinal);
        _updateSourceKey = source;
        if (snapshot.UpdateChecking ||
            (snapshot.UpdateSource.Length > 0 && _prefs.MuteUpdateFaultSource.Length > 0 &&
             !string.Equals(_prefs.MuteUpdateFaultSource, source, StringComparison.Ordinal)))
        {
            ClearUpdateFaultMute();
        }

        UpdateFaultText = IpcMessage.TryParse(snapshot.UpdateSourceError, out var faultKey, out var faultArgs)
            ? Loc.Instance.Get(faultKey, faultArgs)
            : snapshot.UpdateSourceError;
        if (sourceChanged)
        {
            OnPropertyChanged(nameof(ShowUpdateFault));
        }
    }

    // Hides the update warning till the servers name the next revisions.
    [RelayCommand]
    private void SkipConfigUpdate()
    {
        _prefs.SkippedConfigUpdates = ConfigUpdateSkips.Skip(_host.Config.Configs
            .Where(row => row.SubscriptionStale)
            .Select(row => (row.Subscription, _host.Config.OfferedRevision(row.Subscription))), _prefs.SkippedConfigUpdates);
        _prefs.Save();
        NotifyConfigUpdate();
    }

    // Asks the servers of every configuration again; a broken pipe leaves the list as it was.
    private async Task AskServersAsync()
    {
        try
        {
            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpAskServers, []));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
        }
    }

    // Measures every configuration at once; the previous run, if any, is dropped.
    [RelayCommand]
    private void ProbeAll()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _ = RunProbeAsync(cts);
    }

    private async Task RunProbeAsync(CancellationTokenSource cts)
    {
        var rows = _host.Config.Configs.ToArray();
        foreach (var row in rows)
        {
            row.Probing = true;
        }

        ProbeRunning = true;
        try
        {
            // Замер живёт в агенте: там он уходит физическим адаптером, и поднятый туннель его не глотает.
            if (await AgentProbeAsync(rows, cts.Token))
            {
                return;
            }

            // Агент замера не знает. Меряем из окна, а поднятый туннель уводит эхо в себя: чужой сервер
            // отвечает только тому, кто вышел мимо туннеля, и молчание в его сторону о нём ничего не говорит.
            var shielded = rows.Any(row => row.ShowStatusFrame);
            await Task.WhenAll(rows.Select(row => shielded && !row.ShowStatusFrame
                ? ShieldRowAsync(row)
                : ProbeRowAsync(row, cts.Token)));
        }
        finally
        {
            // A run superseded by a newer one leaves the flag to whoever replaced it.
            if (ReferenceEquals(_probeCts, cts))
            {
                ProbeRunning = false;
            }
        }
    }

    // Просит замер у агента и разносит ответ по строкам; false, когда агент этого не умеет.
    private async Task<bool> AgentProbeAsync(IReadOnlyList<ConfigItemViewModel> rows, CancellationToken ct)
    {
        var ack = await SendProbeAsync();
        if (ack is not { Ok: true } || ack.Message.Length == 0)
        {
            return false;
        }

        var measured = new Dictionary<string, SweepRow>(StringComparer.Ordinal);
        var bypassed = false;
        var carriesDefault = false;
        foreach (var line in ack.Message.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (SweepRow.TryParse(line) is { } row)
            {
                measured[row.Config] = row;
                continue;
            }

            var fields = line.Split('\t');
            if (fields.Length > 0 && fields[0] == "path")
            {
                bypassed = fields.Contains("bypass=1", StringComparer.Ordinal);
                carriesDefault = fields.Contains("default=1", StringComparer.Ordinal);
            }
        }

        if (ct.IsCancellationRequested)
        {
            return true;
        }

        // Замер ушёл в туннель: о чужих серверах он ничего не говорит, и они остаются без числа.
        var shielded = carriesDefault && !bypassed;
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var row in rows)
            {
                Settle(row, measured.GetValueOrDefault(row.Name), shielded);
            }
        });

        return true;
    }

    // Кладёт измеренное в строку: у нечего сказать состояние прежнее, у молчания под туннелем - «не видно».
    private static void Settle(ConfigItemViewModel row, SweepRow? measured, bool shielded)
    {
        row.Probing = false;
        if (measured is null)
        {
            return;
        }

        if (shielded && !row.ShowStatusFrame)
        {
            row.ProbeState = ProbeOutcome.Shielded;
            row.ProbeMilliseconds = 0;
            row.ProbeLossPercent = 0;
            return;
        }

        var outcome = measured.State switch
        {
            LegState.Ok or LegState.Weak => ProbeOutcome.Alive,
            LegState.Skipped => ProbeOutcome.NoAddress,
            _ => ProbeOutcome.NoAnswer,
        };

        // Молчание сервера, на котором стоит туннель, прошлый замер не отменяет: эхо ушло в него самого.
        if (outcome != ProbeOutcome.Alive && (row.ShowStatusFrame || row.HandshakeAgeSeconds >= 0))
        {
            return;
        }

        row.ProbeState = outcome;
        row.ProbeMilliseconds = outcome == ProbeOutcome.Alive ? Math.Max(measured.RttMs, 0) : 0;
        row.ProbeLossPercent = outcome == ProbeOutcome.Alive && LinkHealth.LossKnown(measured.LossPercent)
            ? measured.LossPercent
            : 0;
    }

    // Команда замера; оборванная труба - не повод ронять экран, ответа просто нет.
    private async Task<IpcAck?> SendProbeAsync()
    {
        try
        {
            return await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpProbeServers, []));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    // Отмечает строку как не проверяемую из-под туннеля, не тратя на неё замер.
    private static Task ShieldRowAsync(ConfigItemViewModel row)
    {
        Dispatcher.UIThread.Post(() =>
        {
            row.Probing = false;
            row.ProbeState = ProbeOutcome.Shielded;
            row.ProbeMilliseconds = 0;
            row.ProbeLossPercent = 0;
        });
        return Task.CompletedTask;
    }

    // Measures one server off the UI thread and posts the answer back into its row.
    private static async Task ProbeRowAsync(ConfigItemViewModel row, CancellationToken ct)
    {
        var result = await EndpointProbe
            .MeasureAsync(row.Endpoint, row.UseWebSocket ? row.WebSocketFront : string.Empty, ct)
            .ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            row.Probing = false;

            // Эхо уходит в туннель, который стоит на этом сервере, а на переключении сервер и вовсе ни при
            // чём: молчание в ответ прошлый замер не отменяет.
            if (result.Outcome != ProbeOutcome.Alive && (row.ShowStatusFrame || row.HandshakeAgeSeconds >= 0))
            {
                return;
            }

            row.ProbeState = result.Outcome;
            row.ProbeMilliseconds = result.Milliseconds;
            row.ProbeLossPercent = result.LossPercent;
        });
    }

    [RelayCommand(CanExecute = nameof(CanToggleConnection), AllowConcurrentExecutions = true)]
    protected virtual async Task ToggleConnection()
    {
        // The switch is on: the button leads to the system screen carrying always-on, and dials nothing.
        if (AlwaysOnRouting)
        {
            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpOpenVpnSettings, []));
            return;
        }

        if (!ConnectionRequested && ActiveConfig?.Profile.CanConnect == false)
        {
            return;
        }

        await ChangeConnectionAsync(ActiveConfig?.Name, !ConnectionRequested);
    }

    private async Task ChangeConnectionAsync(string? config, bool connect)
    {
        var request = ++_connectionRequest;
        RetryPathIssue = DialPathIssue.None;
        AskActive(connect);
        BoundStatus = connect ? ConnectionStatus.Connecting : ConnectionStatus.Disconnecting;
        ToggleInFlight = true;
        try
        {
            // Выбирает конфигурацию перед подключением.
            if (connect && config is not null)
            {
                SetDialTarget(config);
                await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [config]));
                if (request != _connectionRequest)
                {
                    return;
                }
            }

            var ack = await _connection.SendCommandAsync(
                new IpcCommand(IpcContract.OpSetConnection, [connect ? "connect" : "disconnect"]));
            if (request == _connectionRequest && !ack.Ok)
            {
                SetDialTarget(null);
                SettleActive(!connect);
                if (connect && OwnedByOtherAck(ack))
                {
                    PromptTakeover();
                }
            }
        }
        finally
        {
            if (request == _connectionRequest)
            {
                ToggleInFlight = false;
            }
        }
    }

    internal async Task SelectConfigAsync(string config)
    {
        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [config]));
    }

    // Меняет подключение конфигурации.
    internal Task ToggleConfigConnectionAsync(string config, bool connect) => ChangeConnectionAsync(config, connect);

    // True when the selected config and the running (bound) one differ, so the live tunnel does not match
    // what the card shows.
    private static bool SelectedDiffersFromBound(StatusSnapshot snapshot) =>
        snapshot.SelectedTarget is { Length: > 0 }
        && !string.Equals(snapshot.SelectedTarget, snapshot.BoundTarget, StringComparison.Ordinal);

    // The dial that failed was a move to another configuration, and the tunnel stands on the one before it.
    private static bool KeptOnAnother(StatusSnapshot snapshot) =>
        snapshot.Active
        && snapshot.BoundTarget is { Length: > 0 }
        && snapshot.ConnectFailReason is nameof(ConnectFailureReason.SwitchNoHandshake);

    // Maps the agent's classified failure reason to a localized notice.
    private static string ConnectFailureNotice(StatusSnapshot snapshot)
    {
        var detail = snapshot.ConnectFailDetail.StartsWith("proxy-", StringComparison.Ordinal)
            || snapshot.ConnectFailDetail.StartsWith("xhttp-", StringComparison.Ordinal)
            || snapshot.ConnectFailDetail is "bad-proxy" or "bad-endpoint" or "bad-proxy-target" or "bad-proxy-targets"
            ? TransportProxyWords.Fault(snapshot.ConnectFailDetail) : snapshot.ConnectFailDetail;
        if (KeptOnAnother(snapshot))
        {
            return Loc.Instance.Get("MainVm_NoticeSwitchKept", detail, snapshot.BoundTarget);
        }

        var key = ConnectFailureKey(snapshot.ConnectFailReason);
        return NoticeUsesDetail(key)
            ? Loc.Instance.Get(key, detail)
            : Loc.Instance.Get(key);
    }

    // Reason token -> notice resource key; unknown or unclassified falls back to the generic message.
    private static string ConnectFailureKey(string reasonToken)
    {
        return reasonToken switch
        {
            "ConfigMissing" => "MainVm_NoticeConnectFailed_ConfigMissing",
            "ServiceStartFailed" => "MainVm_NoticeConnectFailed_ServiceStartFailed",
            "ServiceLaunchFailed" => "MainVm_NoticeConnectFailed_ServiceLaunchFailed",
            "UnderlayUnreachable" => "MainVm_NoticeConnectFailed_UnderlayUnreachable",
            "AdapterStartFailed" => "MainVm_NoticeConnectFailed_AdapterStartFailed",
            "NoVpnNode" => "MainVm_NoticeConnectFailed_NoVpnNode",
            "NoHandshake" or "SwitchNoHandshake" => "MainVm_NoticeConnectFailed_NoHandshake",
            "TransportRejected" => "MainVm_NoticeConnectFailed_TransportRejected",
            "Timeout" => "MainVm_NoticeConnectFailed_Timeout",
            "NoTargetSelected" => "MainVm_NoticeConnectFailed_NoTargetSelected",
            "ConfigInvalid" => "MainVm_NoticeConnectFailed_ConfigInvalid",
            "PermissionDenied" => "MainVm_NoticeConnectFailed_PermissionDenied",
            "TooManyRoutes" => "MainVm_NoticeConnectFailed_TooManyRoutes",
            "TunnelSetupFailed" => "MainVm_NoticeConnectFailed_TunnelSetupFailed",
            "EngineStartFailed" => "MainVm_NoticeConnectFailed_EngineStartFailed",
            "EngineUnavailable" => "MainVm_NoticeConnectFailed_EngineUnavailable",
            "LoopbackBlocked" => "MainVm_NoticeConnectFailed_LoopbackBlocked",
            _ => "MainVm_NoticeConnectFailed",
        };
    }

    // Notice keys that format the {0} detail.
    private static bool NoticeUsesDetail(string key)
    {
        return key is "MainVm_NoticeConnectFailed_ServiceStartFailed"
            or "MainVm_NoticeConnectFailed_ServiceLaunchFailed"
            or "MainVm_NoticeConnectFailed_TransportRejected"
            or "MainVm_NoticeConnectFailed_TooManyRoutes"
            or "MainVm_NoticeConnectFailed_TunnelSetupFailed"
            or "MainVm_NoticeConnectFailed_EngineUnavailable";
    }

    /// <summary>
    /// Shows a notice banner. The reconnect banner holds until acted on; other notices auto-hide after 5
    /// seconds. Re-arms only when the notice text changes, so a persistent condition is not re-shown on
    /// every snapshot (and a dismissed banner stays dismissed until a different notice arrives).
    /// </summary>
    public void ShowNotice(string? notice, bool persistent = false)
    {
        if (string.Equals(notice, _lastNotice, StringComparison.Ordinal))
        {
            return;
        }

        _lastNotice = notice;
        NoticeText = notice;
        _noticeTimer.Stop();
        if (notice is null)
        {
            NoticeVisible = false;
            return;
        }

        NoticeVisible = true;
        // The reconnect / failure banner stays up until acted on or the condition clears; other notices auto-hide.
        if (!ReconnectAvailable && !persistent)
        {
            _noticeTimer.Start();
        }
    }

    [RelayCommand]
    private void DismissNotice()
    {
        TakeoverPending = false;
        _noticeTimer.Stop();
        NoticeVisible = false;
    }

    /// <summary>
    /// Reconnects the tunnel from the notice banner: disconnect, wait for teardown, then connect the active config.
    /// </summary>
    [RelayCommand]
    private async Task Reconnect(CancellationToken cancellationToken)
    {
        // A takeover prompt reuses this banner action: switch the tunnel to this account instead of reconnecting.
        if (TakeoverPending)
        {
            TakeoverPending = false;
            await TakeoverAsync();
            return;
        }

        // Gate the power toggle for the duration so a mid-wait connect/disconnect can't wedge the teardown wait.
        // The banner is left to clear on its own: RestartRequired drops after the real disconnect, so the notice
        // goes null on the next snapshot; a failed disconnect leaves it standing instead of vanishing silently.
        Reconnecting = true;
        try
        {
            // A stalled disconnect (#14) is retried as a plain disconnect: the tunnel is still up, not to be re-dialed.
            if (DisconnectFailed)
            {
                await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConnection, ["disconnect"]));
                return;
            }

            // A live tunnel is torn down first; a failed connect (#11) is already down, so skip straight to the dial.
            if (ConnState != 0)
            {
                var target = _dialTarget ?? BoundTarget;
                var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConnection, ["disconnect"]));
                if (!ack.Ok)
                {
                    return;
                }

                if (!await WaitForDisconnectAsync(target, fleetMember: false, cancellationToken))
                {
                    return;
                }
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            if (ActiveConfig is not null)
            {
                await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [ActiveConfig.Name]));
            }

            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConnection, ["connect"]));
        }
        finally
        {
            Reconnecting = false;
        }
    }

    /// <summary>
    /// Waits for the agent to confirm that the tunnel or the named fleet member stopped.
    /// </summary>
    internal async Task<bool> WaitForDisconnectAsync(
        string? target,
        bool fleetMember,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DisconnectSnapshotChanged += Observe;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            if (_disconnectSnapshot is { } snapshot)
            {
                Observe(snapshot);
            }

            var expiry = Task.Delay(timeout ?? DisconnectTimeout, deadline.Token);
            var completed = await Task.WhenAny(stopped.Task, expiry);
            return completed == stopped.Task && !cancellationToken.IsCancellationRequested;
        }
        finally
        {
            DisconnectSnapshotChanged -= Observe;
            deadline.Cancel();
        }

        void Observe(StatusSnapshot snapshot)
        {
            if (fleetMember)
            {
                var member = snapshot.Configs.FirstOrDefault(entry => string.Equals(entry.Name, target, StringComparison.Ordinal));
                if (snapshot.Fleet is { } fleet
                    && member is { Status: ConnectionStatus.Disconnected or ConnectionStatus.Idle }
                    && !fleet.Servers.Any(entry => entry.Wanted && string.Equals(entry.Name, target, StringComparison.Ordinal)))
                {
                    stopped.TrySetResult();
                }

                return;
            }

            var targetStillUp = target is not null && snapshot.Configs.Any(entry =>
                string.Equals(entry.Name, target, StringComparison.Ordinal)
                && entry.Status is ConnectionStatus.Connected or ConnectionStatus.Connecting or ConnectionStatus.Disconnecting);
            if (!snapshot.Active && !targetStillUp
                && snapshot.BoundStatus is not (ConnectionStatus.Connected or ConnectionStatus.Connecting or ConnectionStatus.Disconnecting))
            {
                stopped.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Takes the running tunnel down and waits for the teardown, for an operation the agent refuses while it runs.
    /// </summary>
    public async Task<bool> StopTunnelAsync(CancellationToken cancellationToken = default)
    {
        if (ConnState == 0)
        {
            return true;
        }

        var target = _dialTarget ?? BoundTarget;
        if (cancellationToken.IsCancellationRequested || !await DisconnectAsync())
        {
            return false;
        }

        return await WaitForDisconnectAsync(target, fleetMember: false, cancellationToken);
    }

    // Switches the single machine-wide tunnel to this account after the owned-by-other prompt is accepted.
    private async Task TakeoverAsync()
    {
        IsTunnelActive = true;
        BoundStatus = ConnectionStatus.Connecting;
        ToggleInFlight = true;
        try
        {
            if (ActiveConfig is not null)
            {
                await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSelectConfig, [ActiveConfig.Name]));
            }

            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConnection, ["connect", "takeover"]));
            if (!ack.Ok)
            {
                IsTunnelActive = false;
            }
        }
        finally
        {
            ToggleInFlight = false;
        }
    }

    /// <summary>
    /// Raises the takeover prompt from outside a live connect attempt (a tray connect the agent already refused as
    /// a non-owner routed the user here).
    /// </summary>
    public void RequestTakeover()
    {
        PromptTakeover();
    }

    // Raises the takeover prompt on the notice banner; its action re-sends connect with the takeover flag.
    private void PromptTakeover()
    {
        TakeoverPending = true;
        ReconnectAvailable = true;
        ShowNotice(Loc.Instance.Get("MainVm_NoticeTunnelOwnedByOther"), persistent: true);
    }

    // True when an ack signals the tunnel is owned by another account.
    protected static bool OwnedByOtherAck(IpcAck ack)
    {
        return IpcMessage.TryParse(ack.Message, out var key, out _)
            && string.Equals(key, "Agent_TunnelOwnedByOther", StringComparison.Ordinal);
    }
}
