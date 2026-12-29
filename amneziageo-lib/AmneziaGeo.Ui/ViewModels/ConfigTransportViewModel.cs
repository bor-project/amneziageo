using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// The transport settings of a config: the WebSocket switch with the front of the settings (the server address, the TLS port, an authorization mode - none / basic login+password / path token - with its inputs), taken only while neither the server nor the config names a front, the MTU with its mode, IPv6, the router, inbound access, routing and the signal of the server to disconnect. The mode + inputs are folded into one stored address string on save and parsed back on load. Saving sends set-websocket, and set-signal once that switch differs.
/// </summary>
internal partial class ConfigTransportViewModel : ViewModelBase, IEditScope
{
    // Wait before an edited address is tried, so typing does not dial on every keystroke.
    private const int ProbeDelayMs = 2000;

    public System.Windows.Input.ICommand? ShowServerRoutes { get; set; }
    public bool HasServerRouteView => ShowServerRoutes is not null;

    private readonly IAgentConnection _connection;
    private string _endpoint;
    private CancellationTokenSource? _probeCts;

    // Baseline captured on load / commit / import; the transport is dirty when a field differs from it (#143).
    private bool _baseUseWebSocket;
    private string _baseWebSocketHost = string.Empty;
    private string _baseWebSocketPort = string.Empty;
    private int _baseAuthMode;
    private string _baseWebSocketUser = string.Empty;
    private string _baseWebSocketPassword = string.Empty;
    private string _baseWebSocketToken = string.Empty;
    private string _baseMtu = string.Empty;
    private int _baseMtuMode;
    private int _baseIpv6Mode;
    private bool _baseUseRouter;
    private bool _baseAllowInbound;
    private bool _baseUseRouting;
    private bool _baseAllowSignal;
    private bool _baseHoldTraffic;
    private int _baseVpnDnsMode;
    private string _baseVpnDns = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WebSocketOn))]
    [NotifyPropertyChangedFor(nameof(ShowWebSocketFields))]
    private bool _useWebSocket;

    // Whether the tunnel has a front to be carried to: the one the server offers, the one the config names, or the
    // one of the settings.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WebSocketOn))]
    [NotifyPropertyChangedFor(nameof(ProxyMarkState))]
    private bool _webSocketOpen;

    // Whether the front is the one of the settings: neither the server nor the config names one.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWebSocketFields))]
    private bool _webSocketManual;

    /// <summary>
    /// Whether the tunnel is carried inside a websocket; off wherever the server offers no front.
    /// </summary>
    public bool WebSocketOn
    {
        get => UseWebSocket && WebSocketOpen;
        set
        {
            if (WebSocketOpen)
            {
                UseWebSocket = value;
            }
        }
    }

    [ObservableProperty]
    private string _webSocketHost = string.Empty;

    [ObservableProperty]
    private string _webSocketPort = string.Empty;

    /// <summary>
    /// The host the websocket front is dialled at while the field is empty.
    /// </summary>
    public string WebSocketHostDefault => DefaultHost;

    /// <summary>
    /// The port the websocket front is dialled at while the field is empty.
    /// </summary>
    public string WebSocketPortDefault => Default.Port.ToString(CultureInfo.InvariantCulture);

    // Authorization mode: 0 = none, 1 = basic, 2 = path token.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBasicAuth))]
    [NotifyPropertyChangedFor(nameof(IsTokenAuth))]
    private int _authMode;

    [ObservableProperty]
    private string _webSocketUser = string.Empty;

    [ObservableProperty]
    private string _webSocketPassword = string.Empty;

    [ObservableProperty]
    private string _webSocketToken = string.Empty;

    [ObservableProperty]
    private string _mtu = string.Empty;

    // Where the size comes from: 0 the link, 1 the config text, 2 this field.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMtuReadOnly))]
    [NotifyPropertyChangedFor(nameof(ShowResolvedMtu))]
    [NotifyPropertyChangedFor(nameof(ResolvedMtuText))]
    private int _mtuMode;

    [ObservableProperty]
    private bool _useIpv6;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Ipv6Status))]
    [NotifyPropertyChangedFor(nameof(ShowResolvedMtu))]
    [NotifyPropertyChangedFor(nameof(ResolvedMtuText))]
    private int _ipv6Mode;

    private bool? _ipv6Available;
    private int _resolvedMtu;
    public string Ipv6Status => Loc.Instance.Get(_ipv6Available is null && Ipv6Mode != (int)Decl.Ipv6Mode.Off
        ? "Transport_Ipv6Unknown"
        : Ipv6Mode != (int)Decl.Ipv6Mode.Off && _ipv6Available == true ? "Transport_Ipv6On" : "Transport_Ipv6Off");
    public string ResolvedMtuText
    {
        get
        {
            var size = IsMtuReadOnly ? _resolvedMtu : ConfiguredMtuMinimum ?? 0;
            return size > 0 ? Loc.Instance.Get("Transport_MtuResolved", size) : Loc.Instance.Get("Transport_MtuPending");
        }
    }

    public bool ShowResolvedMtu => IsMtuReadOnly
        || int.TryParse(Mtu, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
            && size >= MtuModes.MinMtu && size < (ConfiguredMtuMinimum ?? MtuModes.Ipv6MinMtu);

    private int? ConfiguredMtuMinimum => Ipv6Mode == (int)Decl.Ipv6Mode.Auto && _ipv6Available is null
        ? null
        : MtuModes.LinkMinimum(UsesIpv6(Ipv6Mode));

    public void RefreshNetworkValues(int resolvedMtu, bool? ipv6Available)
    {
        _resolvedMtu = resolvedMtu;
        _ipv6Available = ipv6Available;
        OnPropertyChanged(nameof(ResolvedMtuText));
        OnPropertyChanged(nameof(ShowResolvedMtu));
        OnPropertyChanged(nameof(Ipv6Status));
    }

    [ObservableProperty]
    private bool _useRouter = true;

    [ObservableProperty]
    private bool _allowInbound;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoutingSwitch))]
    private bool _useRouting = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignalSwitch))]
    private bool _allowSignal = true;

    [ObservableProperty]
    private bool _holdTraffic = true;

    // What the names that go through the VPN are asked of: 0 what the server picked, 1 the network, 2 the resolver of
    // the server, 3 the servers of the field.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVpnDnsReadOnly))]
    [NotifyPropertyChangedFor(nameof(VpnDnsText))]
    [NotifyPropertyChangedFor(nameof(VpnDnsWatermark))]
    [NotifyPropertyChangedFor(nameof(DnsSelection))]
    private int _vpnDnsMode;

    // The servers of its own the field holds while the choice is the field.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VpnDnsText))]
    private string _vpnDns = string.Empty;

    // What the choice the agent holds settles on and whether that is the network.
    private string _vpnDnsShown = string.Empty;
    private bool _vpnDnsNetwork;

    // What the default choice settles on and whether that is the network.
    private string _defaultDns = string.Empty;
    private bool _defaultDnsNetwork;

    // The resolver the server offers inside the tunnel, empty where it offers none.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ServerDnsAvailable))]
    [NotifyPropertyChangedFor(nameof(ServerDnsTip))]
    [NotifyPropertyChangedFor(nameof(VpnDnsText))]
    [NotifyPropertyChangedFor(nameof(DnsMarkState))]
    private string _serverDns = string.Empty;

    /// <summary>
    /// Whether the field shows what the choice settles on rather than servers of its own.
    /// </summary>
    public bool IsVpnDnsReadOnly => VpnDnsMode != (int)Decl.VpnDnsMode.Own;

    /// <summary>
    /// Whether the server offers its resolver inside the tunnel, which the item of the server takes.
    /// </summary>
    public bool ServerDnsAvailable => ServerDns.Length > 0;

    /// <summary>
    /// Why the item of the server is not to be picked; none while it is.
    /// </summary>
    public string? ServerDnsTip => ServerDnsAvailable ? null : Loc.Instance.Get("Main_VpnDnsServerOff");

    /// <summary>
    /// What the field shows: the servers of its own for that choice, what the other choices settle on otherwise.
    /// </summary>
    public string VpnDnsText
    {
        get => (Decl.VpnDnsMode)VpnDnsMode switch
        {
            Decl.VpnDnsMode.Own => VpnDns,
            Decl.VpnDnsMode.Network => NetworkDns(),
            Decl.VpnDnsMode.Server when ServerDns.Length > 0 => ServerDns,
            _ when VpnDnsMode == _baseVpnDnsMode => _vpnDnsNetwork ? NetworkDns() : _vpnDnsShown,
            _ => _defaultDnsNetwork ? NetworkDns() : _defaultDns,
        };
        set
        {
            if (!IsVpnDnsReadOnly)
            {
                VpnDns = value ?? string.Empty;
            }
        }
    }

    /// <summary>
    /// The servers an empty field of its own stands for; none while the field shows what another choice settles on.
    /// </summary>
    public string? VpnDnsWatermark => IsVpnDnsReadOnly ? null : string.Join(", ", Decl.VpnDns.Usual);

    // Whether the server of the configuration leaves the choice about its signal to disconnect to the device.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SignalSwitch))]
    [NotifyPropertyChangedFor(nameof(SignalMarkState))]
    [NotifyPropertyChangedFor(nameof(SignalEditable))]
    private bool _signalOffered;

    // Whether a server of ours answered for the configuration.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyMarkState))]
    [NotifyPropertyChangedFor(nameof(DnsMarkState))]
    [NotifyPropertyChangedFor(nameof(SignalMarkState))]
    private bool _serverOurs;

    /// <summary>
    /// What the signal switch shows: on while the config takes the signal its server leaves to the device.
    /// </summary>
    public bool SignalSwitch
    {
        get => AllowSignal && SignalOffered;
        set => AllowSignal = value;
    }

    /// <summary>
    /// What the server of the configuration is, as the sign of the proxy says it.
    /// </summary>
    public string ProxyMarkState => Loc.Instance.Get(
        !ServerOurs ? "Main_ServerMarkProxyOther" : WebSocketOpen ? "Main_ServerMarkProxyOn" : "Main_ServerMarkProxyOff");

    /// <summary>
    /// What the server of the configuration is, as the sign of the DNS says it.
    /// </summary>
    public string DnsMarkState => Loc.Instance.Get(
        !ServerOurs ? "Main_ServerMarkDnsOther" : ServerDnsAvailable ? "Main_ServerMarkDnsOn" : "Main_ServerMarkDnsOff");

    /// <summary>
    /// What the server of the configuration is, as the sign of the signal to disconnect says it.
    /// </summary>
    public string SignalMarkState => Loc.Instance.Get(
        !ServerOurs ? "Main_ServerMarkSignalOther" : SignalOffered ? "Main_ServerMarkSignalOn" : "Main_ServerMarkSignalOff");

    // Whether the server of the configuration allows none but its own routing lists, which keeps the configuration on
    // the routing list.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RoutingSwitch))]
    [NotifyPropertyChangedFor(nameof(RoutingSwitchTip))]
    [NotifyPropertyChangedFor(nameof(RoutingEditable))]
    private bool _serverListsOnly;

    /// <summary>
    /// What the routing switch shows: on while the server keeps the configuration on the routing list.
    /// </summary>
    public bool RoutingSwitch
    {
        get => UseRouting || ServerListsOnly;
        set => UseRouting = value;
    }

    /// <summary>
    /// Why the routing switch stands where it is; none while it is free.
    /// </summary>
    public string? RoutingSwitchTip => ServerListsOnly ? Loc.Instance.Get("Main_ServerListsOnly")
        : RoutingEditable ? null : Loc.Instance.Get("Transport_ManagedByServer");

    // The reach of the access the agent holds: the whole tunnel network or the server alone.
    private bool _inboundNetwork;

    /// <summary>
    /// The address this machine answers at inside the tunnel.
    /// </summary>
    public string TunnelAddress { get; }

    /// <summary>
    /// Whether that address stands in the interface.
    /// </summary>
    public bool ShowInboundAddress => InboundAvailable && TunnelAddress.Length > 0;

    /// <summary>
    /// Whether this platform holds connections from the tunnel off the machine; only there is the switch worth showing.
    /// </summary>
    public static bool InboundAvailable => !OperatingSystem.IsAndroid();

    // Keeps the router switch out of the interface.
    internal static bool RouterVisible => false;

    /// <summary>
    /// Whether this platform can decide connections of its own at all; only there is the switch worth showing.
    /// </summary>
    public static bool RouterAvailable => RouterVisible && OperatingSystem.IsAndroid();

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    // Narrow-pane layout flag, pushed by the view from its own width.
    [ObservableProperty]
    private bool _isCompact;

    // What the front answered the last time the edited address was tried.
    [ObservableProperty]
    private string _probeMessage = string.Empty;

    [ObservableProperty]
    private bool _probeFailed;

    [ObservableProperty]
    private bool _isProbing;

    /// <summary>
    /// ctor
    /// </summary>
    public ConfigTransportViewModel(IAgentConnection connection, string name, bool useWebSocket, int mtu, bool useIpv6, MtuMode mtuMode = AmneziaGeo.Decl.MtuMode.Auto, int resolvedMtu = 0, bool useRouter = true, bool allowInbound = false, bool inboundNetwork = false, string address = "", bool webSocketOpen = false, bool useRouting = true, bool webSocketManual = false, string endpoint = "", string webSocketHost = "", int webSocketPort = 0, bool allowSignal = true, bool signalOffered = false, bool holdTraffic = true, VpnDnsMode vpnDnsMode = Decl.VpnDnsMode.Default, string vpnDns = "", string vpnDnsShown = "", bool vpnDnsNetwork = false, string serverDns = "", string defaultDns = "", bool defaultDnsNetwork = false, Decl.Ipv6Mode? ipv6Mode = null, bool? ipv6Available = null)
    {
        _connection = connection;
        ConfigName = name;
        _endpoint = endpoint;
        _useWebSocket = useWebSocket;
        _webSocketOpen = webSocketOpen;
        _webSocketManual = webSocketManual;
        _useIpv6 = useIpv6;
        _ipv6Mode = (int)(ipv6Mode ?? (useIpv6 ? Decl.Ipv6Mode.On : Decl.Ipv6Mode.Off));
        _ipv6Available = ipv6Available;
        _resolvedMtu = resolvedMtu;
        _useRouter = useRouter;
        _allowInbound = allowInbound;
        _inboundNetwork = inboundNetwork;
        _useRouting = useRouting;
        _allowSignal = allowSignal;
        _signalOffered = signalOffered;
        _holdTraffic = holdTraffic;
        _vpnDnsMode = (int)vpnDnsMode;
        _vpnDns = vpnDns;
        _vpnDnsShown = vpnDnsShown;
        _vpnDnsNetwork = vpnDnsNetwork;
        _serverDns = serverDns;
        _defaultDns = defaultDns;
        _defaultDnsNetwork = defaultDnsNetwork;
        TunnelAddress = FormatAddresses(address);
        _mtuMode = (int)mtuMode;

        // Only the custom mode shows a size of its own; the other two show what the agent settled on.
        var shown = mtuMode == AmneziaGeo.Decl.MtuMode.Custom ? mtu : resolvedMtu > 0 ? resolvedMtu : mtu;
        _mtu = shown > 0 ? shown.ToString(CultureInfo.InvariantCulture) : "1420";

        // Parse the stored address; an empty host stands for the default front.
        var (host, port, user, password, token, mode) = ParseStored(webSocketHost);
        _webSocketHost = host;
        _authMode = mode;
        _webSocketUser = user;
        _webSocketPassword = password;
        _webSocketToken = token;
        var shownPort = port > 0 ? port : webSocketPort;
        _webSocketPort = shownPort > 0 ? shownPort.ToString(CultureInfo.InvariantCulture) : string.Empty;

        // Seeded (backing fields set, no OnChanged fired): this state is the clean baseline (#143).
        ApplyProxyCatalog([], null, false);
        CaptureBaseline();
    }

    // Dirty tracking suppressed while applying an import / reverting so those bulk field writes do not flip the
    // flag mid-way (#143). Field changes mark the item dirty; the header Save commits, the header Cancel reverts.
    private bool _applying;

    /// <summary>
    /// Autosave the open-config transport: a toggle / combo commits at once, text fields on blur.
    /// </summary>
    public bool AutoSave { get; set; }

    private bool _committing;
    private bool _commitPending;

    partial void OnUseWebSocketChanged(bool value)
    {
        MarkDirty();
        ScheduleProbe();
        FireAutoSave();
    }

    partial void OnWebSocketHostChanged(string value)
    {
        MarkDirty();
        ScheduleProbe();
    }

    partial void OnWebSocketPortChanged(string value)
    {
        MarkDirty();
        ScheduleProbe();
    }

    partial void OnAuthModeChanged(int value)
    {
        MarkDirty();
        ScheduleProbe();
        FireAutoSave();
    }

    partial void OnWebSocketUserChanged(string value)
    {
        MarkDirty();
        ScheduleProbe();
    }

    partial void OnWebSocketPasswordChanged(string value)
    {
        MarkDirty();
        ScheduleProbe();
    }

    partial void OnWebSocketTokenChanged(string value)
    {
        MarkDirty();
        ScheduleProbe();
    }

    partial void OnProbeFailedChanged(bool value) => ProbeChanged?.Invoke(this, EventArgs.Empty);

    partial void OnMtuChanged(string value)
    {
        OnPropertyChanged(nameof(ShowResolvedMtu));
        OnPropertyChanged(nameof(ResolvedMtuText));
        MarkDirty();
    }

    partial void OnMtuModeChanged(int value)
    {
        MarkDirty();
        FireAutoSave();
    }

    /// <summary>
    /// Whether the size is the client's to pick, which leaves the field to read.
    /// </summary>
    public bool IsMtuReadOnly => MtuModes.IsReadOnly(MtuModes.From(MtuMode));

    partial void OnUseIpv6Changed(bool value) => Ipv6Mode = (int)(value ? Decl.Ipv6Mode.On : Decl.Ipv6Mode.Off);

    partial void OnIpv6ModeChanged(int value)
    {
        SetProperty(ref _useIpv6, UsesIpv6(value), nameof(UseIpv6));
        MarkDirty();
        FireAutoSave();
    }

    partial void OnUseRouterChanged(bool value)
    {
        MarkDirty();
        FireAutoSave();
    }

    partial void OnAllowInboundChanged(bool value)
    {
        MarkDirty();
        FireAutoSave();
    }

    partial void OnUseRoutingChanged(bool value)
    {
        if (TunEditor is { } editor)
        {
            editor.SetServerMode(editor.ServerFakeDnsAvailable, value);
        }

        MarkDirty();
        FireAutoSave();
    }

    partial void OnAllowSignalChanged(bool value)
    {
        MarkDirty();
        FireAutoSave();
    }

    partial void OnHoldTrafficChanged(bool value)
    {
        MarkDirty();
        FireAutoSave();
    }

    partial void OnVpnDnsModeChanged(int value)
    {
        MarkDirty();
        FireAutoSave();
    }

    partial void OnVpnDnsChanged(string value) => MarkDirty();

    /// <summary>
    /// Takes what the choice held by the agent and the default one settle on and the resolver the server offers, from a
    /// fresh snapshot.
    /// </summary>
    public void Settled(string shown, bool network, string server, string defaultDns = "", bool defaultNetwork = false)
    {
        _vpnDnsShown = shown;
        _vpnDnsNetwork = network;
        _defaultDns = defaultDns;
        _defaultDnsNetwork = defaultNetwork;
        ServerDns = server;
        OnPropertyChanged(nameof(VpnDnsText));
    }

    // The words the field shows for the name servers of the network of the device.
    private static string NetworkDns() => Loc.Instance.Get("Main_VpnDnsNetworkField");

    /// <inheritdoc />
    public bool IsDirty { get; private set; }

    public bool ConnectionChanged => ProxyConnectionChanged
        || UseWebSocket != _baseUseWebSocket
        || MtuMode != _baseMtuMode
        || MtuMode == (int)Decl.MtuMode.Custom && !string.Equals(Mtu.Trim(), _baseMtu.Trim(), StringComparison.Ordinal)
        || Ipv6Mode != _baseIpv6Mode && (_ipv6Available is null || UsesIpv6(Ipv6Mode) != UsesIpv6(_baseIpv6Mode))
        || UseRouter != _baseUseRouter
        || AllowInbound != _baseAllowInbound
        || UseRouting != _baseUseRouting
        || AllowSignal != _baseAllowSignal
        || HoldTraffic != _baseHoldTraffic
        || VpnDnsMode != _baseVpnDnsMode
        || VpnDnsMode == (int)Decl.VpnDnsMode.Own && !string.Equals(VpnDns.Trim(), _baseVpnDns.Trim(), StringComparison.Ordinal)
        || !_baseProxyChosen && UseWebSocket && WebSocketManual
            && (!string.Equals(WebSocketHost, _baseWebSocketHost, StringComparison.Ordinal)
                || !string.Equals(WebSocketPort, _baseWebSocketPort, StringComparison.Ordinal)
                || AuthMode != _baseAuthMode
                || !string.Equals(WebSocketUser, _baseWebSocketUser, StringComparison.Ordinal)
                || !string.Equals(WebSocketPassword, _baseWebSocketPassword, StringComparison.Ordinal)
                || !string.Equals(WebSocketToken, _baseWebSocketToken, StringComparison.Ordinal));

    private bool WebSocketAddressChanged => !string.Equals(WebSocketHost, _baseWebSocketHost, StringComparison.Ordinal)
        || !string.Equals(WebSocketPort, _baseWebSocketPort, StringComparison.Ordinal)
        || AuthMode != _baseAuthMode
        || !string.Equals(WebSocketUser, _baseWebSocketUser, StringComparison.Ordinal)
        || !string.Equals(WebSocketPassword, _baseWebSocketPassword, StringComparison.Ordinal)
        || !string.Equals(WebSocketToken, _baseWebSocketToken, StringComparison.Ordinal);

    private bool UsesIpv6(int mode) => mode == (int)Decl.Ipv6Mode.On
        || mode == (int)Decl.Ipv6Mode.Auto && _ipv6Available == true;

    /// <inheritdoc />
    public event EventHandler? DirtyChanged;

    private void MarkDirty()
    {
        if (_applying)
        {
            return;
        }

        // Any edit clears a stale validation / status line (#3).
        StatusMessage = string.Empty;

        var dirty = ServicePortDirty || ProxySelectionDirty || _draftProxyPlanChanged || UseWebSocket != _baseUseWebSocket
            || !string.Equals(WebSocketHost, _baseWebSocketHost, StringComparison.Ordinal)
            || !string.Equals(WebSocketPort, _baseWebSocketPort, StringComparison.Ordinal)
            || AuthMode != _baseAuthMode
            || !string.Equals(WebSocketUser, _baseWebSocketUser, StringComparison.Ordinal)
            || !string.Equals(WebSocketPassword, _baseWebSocketPassword, StringComparison.Ordinal)
            || !string.Equals(WebSocketToken, _baseWebSocketToken, StringComparison.Ordinal)
            || !string.Equals(Mtu, _baseMtu, StringComparison.Ordinal)
            || MtuMode != _baseMtuMode
            || Ipv6Mode != _baseIpv6Mode
            || UseRouter != _baseUseRouter
            || AllowInbound != _baseAllowInbound
            || UseRouting != _baseUseRouting
            || AllowSignal != _baseAllowSignal
            || HoldTraffic != _baseHoldTraffic
            || VpnDnsMode != _baseVpnDnsMode
            || !string.Equals(VpnDns, _baseVpnDns, StringComparison.Ordinal);
        if (dirty != IsDirty)
        {
            IsDirty = dirty;
            DirtyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public void CaptureBaseline()
    {
        CaptureProxyBaseline();
        _baseServicesPort = ServicesPort;
        _baseUseWebSocket = UseWebSocket;
        _baseWebSocketHost = WebSocketHost ?? string.Empty;
        _baseWebSocketPort = WebSocketPort ?? string.Empty;
        _baseAuthMode = AuthMode;
        _baseWebSocketUser = WebSocketUser ?? string.Empty;
        _baseWebSocketPassword = WebSocketPassword ?? string.Empty;
        _baseWebSocketToken = WebSocketToken ?? string.Empty;
        _baseMtu = Mtu ?? string.Empty;
        _baseMtuMode = MtuMode;
        _baseIpv6Mode = Ipv6Mode;
        _baseUseRouter = UseRouter;
        _baseAllowInbound = AllowInbound;
        _baseUseRouting = UseRouting;
        _baseAllowSignal = AllowSignal;
        _baseHoldTraffic = HoldTraffic;
        _baseVpnDnsMode = VpnDnsMode;
        _baseVpnDns = VpnDns ?? string.Empty;
        if (IsDirty)
        {
            IsDirty = false;
            DirtyChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public void Revert()
    {
        _applying = true;
        try
        {
            RevertProxyChoice();
            ServicesPort = _baseServicesPort;
            UseWebSocket = _baseUseWebSocket;
            WebSocketHost = _baseWebSocketHost;
            WebSocketPort = _baseWebSocketPort;
            AuthMode = _baseAuthMode;
            WebSocketUser = _baseWebSocketUser;
            WebSocketPassword = _baseWebSocketPassword;
            WebSocketToken = _baseWebSocketToken;
            Mtu = _baseMtu;
            MtuMode = _baseMtuMode;
            Ipv6Mode = _baseIpv6Mode;
            UseRouter = _baseUseRouter;
            AllowInbound = _baseAllowInbound;
            UseRouting = _baseUseRouting;
            AllowSignal = _baseAllowSignal;
            HoldTraffic = _baseHoldTraffic;
            VpnDnsMode = _baseVpnDnsMode;
            VpnDns = _baseVpnDns;
            StatusMessage = string.Empty;
        }
        finally
        {
            _applying = false;
        }

        MarkDirty();
    }

    /// <summary>
    /// The configuration name being edited.
    /// </summary>
    public string ConfigName { get; private set; }

    /// <summary>
    /// Retargets these settings at a (newly-created) config name before committing them. Used by the config
    /// create form, which builds the transport editor before the config exists and only knows the final name
    /// at save time (#143).
    /// </summary>
    public void Retarget(string name) => ConfigName = name;

    /// <summary>
    /// Наводит черновые настройки на эндпоинт и фронт из распознанного текста конфигурации. Используется формой
    /// добавления, где конфигурации ещё нет и её сервер ещё не спрошен.
    /// </summary>
    public void SeedEndpoint(string endpoint, string front = "")
    {
        _endpoint = endpoint;
        _draftProxyTarget = null;
        _draftProxyServerKey = string.Empty;
        OnPropertyChanged(nameof(ProxyTargetIdentity));
        WebSocketOpen = true;
        WebSocketManual = front.Length == 0;
        OnPropertyChanged(nameof(WebSocketHostDefault));
        OnPropertyChanged(nameof(WebSocketPortDefault));
    }

    /// <summary>
    /// Whether this platform carries the tunnel over a WebSocket proxy.
    /// </summary>
    public bool SupportsWebSocket => UiPlatform.SupportsWebSocket;

    /// <summary>
    /// Whether the platform note replaces the WebSocket controls.
    /// </summary>
    public bool WebSocketUnavailable => !UiPlatform.SupportsWebSocket;

    /// <summary>
    /// Whether the WebSocket address fields are shown: the switch is on and the front is the one of the settings.
    /// </summary>
    public bool ShowWebSocketFields => UseWebSocket && WebSocketManual && UiPlatform.SupportsWebSocket;

    /// <summary>
    /// True when the login+password auth mode is selected (mode 1).
    /// </summary>
    public bool IsBasicAuth => AuthMode == 1;

    /// <summary>
    /// True when the path-token auth mode is selected (mode 2).
    /// </summary>
    public bool IsTokenAuth => AuthMode == 2;

    /// <inheritdoc />
    public bool CanCommit()
    {
        if (!IsXray && ConfigTransport.PortOf(ServicesPort) < 0)
        {
            StatusMessage = Loc.Instance.Get("Transport_InvalidPort");
            return false;
        }

        if (!IsXray && UseWebSocket && WebSocketManual && ConfigTransport.PortOf(WebSocketPort) < 0)
        {
            StatusMessage = Loc.Instance.Get("Transport_InvalidPort");
            return false;
        }

        var mtuVal = Mtu.Trim();
        if (!IsMtuReadOnly && (IsXray || mtuVal.Length > 0)
            && (!int.TryParse(mtuVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mtu) || mtu is < MtuModes.MinMtu or > MtuModes.MaxMtu))
        {
            StatusMessage = Loc.Instance.Get("Transport_InvalidMtu", MtuModes.MinMtu, MtuModes.MaxMtu);
            return false;
        }

        if (!IsVpnDnsReadOnly && Decl.VpnDns.Odd(VpnDns) is { Count: > 0 } odd)
        {
            StatusMessage = string.Format(CultureInfo.CurrentCulture, Loc.Instance.Get("Agent_VpnDnsBad"), string.Join(", ", odd));
            return false;
        }

        if (!IsVpnDnsReadOnly && Decl.VpnDns.LacksV4(VpnDns))
        {
            StatusMessage = Loc.Instance.Get("Agent_VpnDnsV4");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Persists the transport settings through the agent (#143 header Save); returns whether it succeeded. An
    /// invalid port / MTU fails without a write and surfaces its reason, keeping the item dirty. The front of the
    /// settings travels only while it is the one the tunnel takes. Applies on reconnect.
    /// </summary>
    public async Task<bool> CommitAsync()
    {
        if (!CanCommit())
        {
            return false;
        }

        IsBusy = true;
        try
        {
            if (IsXray)
            {
                return await SaveProfileChoicesAsync();
            }

            // A size travels only with the mode that takes one; the others keep whatever was stored.
            var mtuVal = IsMtuReadOnly ? string.Empty : Mtu.Trim();
            var network = WholeNetwork();
            var args = new List<string>
            {
                ConfigName,
                UseWebSocket ? "on" : "off",
                mtuVal,
                Ipv6Modes.Text((Decl.Ipv6Mode)Ipv6Mode),
                MtuModes.Text(MtuModes.From(MtuMode)),
                UseRouter ? "on" : "off",
                AllowInbound ? "on" : "off",
                network ? "on" : "off",
                UseRouting ? "on" : "off",
            };
            if (WebSocketManual && WebSocketAddressChanged)
            {
                // Fold the host + auth mode / inputs into the stored address string.
                var wsPort = Math.Max(ConfigTransport.PortOf(WebSocketPort), 0);
                args.Add(wsPort.ToString(CultureInfo.InvariantCulture));
                args.Add(Stored(wsPort));
            }

            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetWebSocket, [.. args]));
            if (ack.Ok)
            {
                _inboundNetwork = network;
            }

            // The signal switch goes in a command of its own once it differs from the stored one.
            if (ack.Ok && AllowSignal != _baseAllowSignal)
            {
                ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetSignal, [ConfigName, AllowSignal ? "on" : "off"]));
            }

            // The hold of the traffic goes in a command of its own once it differs from the stored one.
            if (ack.Ok && HoldTraffic != _baseHoldTraffic)
            {
                ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetHoldTraffic, [ConfigName, HoldTraffic ? "on" : "off"]));
            }

            // The choice of the name servers of the names through the VPN goes in a command of its own once it differs.
            if (ack.Ok && (VpnDnsMode != _baseVpnDnsMode || !string.Equals(VpnDns, _baseVpnDns, StringComparison.Ordinal)))
            {
                var mode = (Decl.VpnDnsMode)VpnDnsMode;
                ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetConfigVpnDns, [ConfigName, Decl.VpnDns.NameOf(mode), mode == Decl.VpnDnsMode.Own ? VpnDns.Trim() : string.Empty]));
            }

            if (ack.Ok && ProxySelectionDirty)
            {
                await SaveProxySelectionAsync();
                if (ProxySelectionDirty)
                {
                    return false;
                }
            }

            if (ack.Ok && !await SaveDraftProxyPlanAsync())
            {
                return false;
            }

            // Only a failure reason stays inline; a reconnect need shows as the mark by the connect control (RestartRequired).
            if (ack.Ok && ServicePortDirty)
            {
                ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetServicesPort,
                    [ConfigName, ConfigTransport.PortOf(ServicesPort).ToString(CultureInfo.InvariantCulture)]));
            }

            StatusMessage = ack.Ok ? string.Empty : ack.Message;
            return ack.Ok;
        }
        finally
        {
            IsBusy = false;
        }
    }

    // The reach of the access to send: the one the agent holds while the switch stays on, the whole network once it is turned on here.
    private bool WholeNetwork() => AllowInbound && (!_baseAllowInbound || _inboundNetwork);

    // Toggle / combo autosave: fire-and-forget the serialized commit.
    private void FireAutoSave()
    {
        if (AutoSave)
        {
            _ = AutoSaveAsync();
        }
    }

    // Serialized autosave for the open config, shared by toggle changes and the field-blur handler. A change that
    // arrives mid-commit re-runs once the in-flight commit settles, and the baseline is blessed only when the sent
    // state is still current - so a value changed during the commit is resent, not silently marked clean.
    public async Task AutoSaveAsync()
    {
        if (_applying)
        {
            return;
        }

        if (_committing)
        {
            _commitPending = true;
            return;
        }

        _committing = true;
        try
        {
            do
            {
                _commitPending = false;
                if (!IsDirty)
                {
                    break;
                }

                if (await CommitAsync() && !_commitPending)
                {
                    CaptureBaseline();
                }
            }
            while (_commitPending);
        }
        finally
        {
            _committing = false;
        }
    }

    /// <summary>
    /// Raised when the front check changed its verdict.
    /// </summary>
    public event EventHandler? ProbeChanged;

    /// <summary>
    /// Drops a pending front check; the editor is being closed. The check itself releases its source once it
    /// has stopped using the token.
    /// </summary>
    public void CancelProbe()
    {
        _probeCts?.Cancel();
        _probeCts = null;
    }

    // Every edit restarts the wait, so typing dials nothing; the front is asked once the address stands still.
    private void ScheduleProbe()
    {
        CancelProbe();
        IsProbing = false;
        ProbeMessage = string.Empty;
        ProbeFailed = false;
        if (_applying || !UseWebSocket || !WebSocketManual || !UiPlatform.SupportsWebSocket)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _ = ProbeAsync(cts);
    }

    // Asks the front for the upgrade the carrier would ask for. A refusal does not hold the save back: it says
    // what will not work, and the setting is kept as typed.
    private async Task ProbeAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(ProbeDelayMs, cts.Token);
            var port = ConfigTransport.PortOf(WebSocketPort);
            if (port < 0)
            {
                return;
            }

            IsProbing = true;
            ProbeMessage = Loc.Instance.Get("Transport_ProbeRunning");
            var (outcome, detail) = await EndpointProbe.CheckFrontAsync(_endpoint, Stored(port), port, cts.Token);
            if (cts.IsCancellationRequested)
            {
                return;
            }

            IsProbing = false;
            ProbeMessage = EndpointProbe.Describe(outcome, detail);
            ProbeFailed = outcome != WsFrontOutcome.Ok;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// Builds the stored address from the host field and the selected auth mode: a bare host when no auth, a wss://user:pass@host:port URL for login+password (user/pass percent-escaped), or a wss://host:port/token URL for a token. The port is baked into any URL form so it is not lost to the wss default (443).
    /// </summary>
    private string ComposeAddress(int port)
    {
        var host = ExtractHost(WebSocketHost);
        if (host.Length == 0)
        {
            host = DefaultHost;
        }

        if (AuthMode == 1)
        {
            var user = WebSocketUser.Trim();
            if (user.Length > 0)
            {
                var userInfo = Uri.EscapeDataString(user);
                if (WebSocketPassword.Length > 0)
                {
                    userInfo += ":" + Uri.EscapeDataString(WebSocketPassword);
                }

                return $"wss://{userInfo}@{host}:{port}";
            }
        }
        else if (AuthMode == 2)
        {
            var token = WebSocketToken.Trim().Trim('/');
            if (token.Length > 0)
            {
                return $"wss://{host}:{port}/{token}";
            }
        }

        return host;
    }

    /// <summary>
    /// Splits a stored address into (host, port, user, password, token, mode). Accepts an empty value, a
    /// bare host, or a ws(s):// URL carrying optional basic-auth user info and/or a path token.
    /// </summary>
    private static (string Host, int Port, string User, string Password, string Token, int Mode) ParseStored(string? stored)
    {
        var value = stored?.Trim() ?? string.Empty;
        if (value.Length == 0)
        {
            return (string.Empty, 0, string.Empty, string.Empty, string.Empty, 0);
        }

        if (value.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host))
        {
            var token = uri.AbsolutePath.Trim('/');
            var userInfo = uri.UserInfo ?? string.Empty;
            if (userInfo.Length > 0)
            {
                var colon = userInfo.IndexOf(':');
                var user = colon >= 0 ? userInfo[..colon] : userInfo;
                var pass = colon >= 0 ? userInfo[(colon + 1)..] : string.Empty;
                return (uri.Host, uri.Port, Uri.UnescapeDataString(user), Uri.UnescapeDataString(pass), token, 1);
            }

            if (token.Length > 0)
            {
                return (uri.Host, uri.Port, string.Empty, string.Empty, token, 2);
            }

            return (uri.Host, uri.Port, string.Empty, string.Empty, string.Empty, 0);
        }

        return (value, 0, string.Empty, string.Empty, string.Empty, 0);
    }

    // Reduce a pasted ws(s):// URL to its host; a bare host passes through.
    private static string ExtractHost(string field)
    {
        var value = field?.Trim() ?? string.Empty;
        if (value.Contains("://", StringComparison.Ordinal)
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && !string.IsNullOrEmpty(uri.Host))
        {
            return uri.Host;
        }

        return value;
    }

    // Drops a single-host prefix, which says nothing next to the address itself.
    private static string FormatAddresses(string addresses)
    {
        var parts = addresses.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.EndsWith("/32", StringComparison.Ordinal) || part.EndsWith("/128", StringComparison.Ordinal)
                ? part[..part.LastIndexOf('/')]
                : part);
        return string.Join(", ", parts);
    }

    // The front that stands while the fields are empty: the host and the port of the Endpoint.
    private WsEndpoint Default => WsEndpoint.Default(_endpoint, string.Empty);

    // The host of that front as an address takes it.
    private string DefaultHost => Default.Host.Contains(':', StringComparison.Ordinal) && !Default.Host.StartsWith('[')
        ? $"[{Default.Host}]"
        : Default.Host;

    // The address as it is stored: empty while it names the default host with no account and no path.
    private string Stored(int port)
    {
        var composed = ComposeAddress(port > 0 ? port : Default.Port);

        return string.Equals(composed, DefaultHost, StringComparison.OrdinalIgnoreCase) ? string.Empty : composed;
    }
}
