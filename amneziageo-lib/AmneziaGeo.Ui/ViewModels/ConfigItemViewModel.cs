using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Media;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// A single configuration row in the list.
/// </summary>
internal partial class ConfigItemViewModel : ViewModelBase
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    [NotifyPropertyChangedFor(nameof(Profile))]
    [NotifyPropertyChangedFor(nameof(CardActionText))]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(ProfileTags))]
    private bool _isXray;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Profile))]
    [NotifyPropertyChangedFor(nameof(CardActionText))]
    private bool _supportsXray;

    public ProfilePresentation Profile => ProfilePresentation.Select(IsXray, SupportsXray);

    private VpnGroupViewModel? _linked;

    public VpnGroupViewModel Linked => _linked ??= new VpnGroupViewModel(this);

    public string HomeName => Linked.ActiveName ?? Name;

    public IReadOnlyList<CardTag> ProfileTags => [BuildProfileTag()];

    internal void UpdateLinkedLabels()
    {
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(CardAddress));
        OnPropertyChanged(nameof(HasAddress));
        OnPropertyChanged(nameof(HomeName));
        OnPropertyChanged(nameof(ProfileTags));
    }

    private readonly ObservableCollection<CardTag> _tags = [];

    private AsyncRelayCommand? _toggleWebSocket;
    private AsyncRelayCommand? _toggleRouter;


    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HomeName))]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardAddress))]
    [NotifyPropertyChangedFor(nameof(HasAddress))]
    private string _endpoint = string.Empty;

    [ObservableProperty]
    private bool _geoSplit;

    [ObservableProperty]
    private IReadOnlyList<string> _rules = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    [NotifyPropertyChangedFor(nameof(CardAddress))]
    [NotifyPropertyChangedFor(nameof(HasAddress))]
    private bool _useWebSocket;

    [ObservableProperty]
    private string _dns = string.Empty;

    [ObservableProperty]
    private string _exclusions = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private int _mtu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private int _configMtu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private MtuMode _mtuMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private int _resolvedMtu;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private bool _useIpv6;

    public Ipv6Mode? Ipv6Mode { get; set; }
    public bool? Ipv6Available { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private bool _useRouter = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private bool _useRouting = true;

    [ObservableProperty]
    private bool _allowInbound;

    [ObservableProperty]
    private bool _inboundNetwork;

    [ObservableProperty]
    private bool _allowSignal = true;

    [ObservableProperty]
    private bool _signalOffered;

    // Whether the server allows none but its own routing lists, which keeps the configuration on the routing list.
    [ObservableProperty]
    private bool _serverListsOnly;

    // Whether a server of ours answered for the configuration.
    [ObservableProperty]
    private bool _serverOurs;

    [ObservableProperty]
    private bool _holdTraffic = true;

    // What the names that go through the VPN are asked of, the servers of its own, what the choice settles on, whether
    // it settles on the network, and the resolver the server offers inside the tunnel.
    [ObservableProperty]
    private VpnDnsMode _vpnDnsMode;

    [ObservableProperty]
    private string _vpnDns = string.Empty;

    [ObservableProperty]
    private string _vpnDnsShown = string.Empty;

    [ObservableProperty]
    private bool _vpnDnsNetwork;

    [ObservableProperty]
    private string _serverDns = string.Empty;

    [ObservableProperty]
    private string _defaultDns = string.Empty;

    [ObservableProperty]
    private bool _defaultDnsNetwork;

    [ObservableProperty]
    private string _address = string.Empty;

    // Вход WebSocket, куда идёт туннель: предложенный сервером, названный конфигурацией или из настроек; пустой,
    // когда наш сервер его не предлагает.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CardAddress))]
    [NotifyPropertyChangedFor(nameof(HasAddress))]
    [NotifyPropertyChangedFor(nameof(WebSocketOffered))]
    [NotifyPropertyChangedFor(nameof(Tags))]
    private string _webSocketFront = string.Empty;

    /// <summary>
    /// Есть ли у туннеля вход WebSocket.
    /// </summary>
    public bool WebSocketOffered => WebSocketFront.Length > 0;

    // Вход WebSocket из настроек: адрес (хост или ws(s)://) и порт.
    [ObservableProperty]
    private string _webSocketHost = string.Empty;

    [ObservableProperty]
    private int _webSocketPort;

    // Берёт ли туннель вход из настроек: ни сервер, ни конфигурация его не называют.
    [ObservableProperty]
    private bool _webSocketManual;

    /// <summary>
    /// Подписка, которой конфигурация пришла; пустая строка у пришедшей откуда угодно ещё.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags))]
    [NotifyPropertyChangedFor(nameof(FromSubscription))]
    [NotifyPropertyChangedFor(nameof(ShowLegacyRefresh))]
    [NotifyPropertyChangedFor(nameof(SubscriptionOff))]
    [NotifyPropertyChangedFor(nameof(SubscriptionOffText))]
    [NotifyPropertyChangedFor(nameof(SubscriptionRefreshable))]
    private string _subscription = string.Empty;

    /// <summary>
    /// Перестала ли подписка её нести. Такую конфигурацию сам никто не сносит.
    /// </summary>
    [ObservableProperty]
    private bool _subscriptionGone;

    /// <summary>
    /// Держит ли сервер другую ревизию подписки, чем прочитанная последней.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscriptionRefreshable))]
    private bool _subscriptionStale;

    /// <summary>
    /// Крутится ли значок обновления подписки на карточке.
    /// </summary>
    [ObservableProperty]
    private bool _subscriptionRefreshing;

    /// <summary>
    /// Почему сервер держит подписку выключенной: сертификат, который берут не все клиенты; пусто, пока не держит.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscriptionOff))]
    [NotifyPropertyChangedFor(nameof(SubscriptionOffText))]
    [NotifyPropertyChangedFor(nameof(SubscriptionRefreshable))]
    private string _subscriptionFault = string.Empty;

    /// <summary>
    /// Дата, имя или удостоверяющий центр, о которых причина.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscriptionOffText))]
    private string _subscriptionFaultDetail = string.Empty;

    /// <summary>
    /// Ведётся ли конфигурация подпиской.
    /// </summary>
    public bool FromSubscription => Subscription.Length > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLegacyRefresh))]
    private SubscriptionProfileViewModel? _personalProfile;

    public bool ShowLegacyRefresh => FromSubscription && PersonalProfile is null;

    /// <summary>
    /// Держит ли сервер подписку конфигурации выключенной.
    /// </summary>
    public bool SubscriptionOff => FromSubscription && SubscriptionFault.Length > 0;

    /// <summary>
    /// Что сказать у знака «!» о выключенной подписке.
    /// </summary>
    public string SubscriptionOffText => SubscriptionOff
        ? Loc.Instance.Get("Main_SubscriptionOffText", CertificateWords.Of(SubscriptionFault, SubscriptionFaultDetail))
        : string.Empty;

    /// <summary>
    /// Можно ли перечитать подписку с карточки: сервер держит другую ревизию и не выключил подписку.
    /// </summary>
    public bool SubscriptionRefreshable => SubscriptionStale && !SubscriptionOff;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowStatusFrame))]
    [NotifyPropertyChangedFor(nameof(CardActionText))]
    [NotifyPropertyChangedFor(nameof(CardBusy))]
    [NotifyPropertyChangedFor(nameof(CardPowerBrush))]
    [NotifyPropertyChangedFor(nameof(CardPowerBorderBrush))]
    [NotifyPropertyChangedFor(nameof(CardPowerForeground))]
    [NotifyPropertyChangedFor(nameof(CardPowerOn))]
    [NotifyPropertyChangedFor(nameof(CardStatusBrush))]
    [NotifyPropertyChangedFor(nameof(LinkSilent))]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(CardLossText))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    private string _status = ConnectionStatus.Idle;

    /// <summary>
    /// Whether the row wears its frame in the connection colour: the configuration the tunnel is bound to.
    /// </summary>
    public bool ShowStatusFrame => Status is ConnectionStatus.Connected
        or ConnectionStatus.Connecting
        or ConnectionStatus.Disconnecting;

    /// <summary>
    /// Действие кнопки карточки словом: со своей конфигурации карточка туннель снимает, на всякой другой -
    /// поднимает.
    /// </summary>
    public string CardActionText =>
        Profile.ConnectRestriction ?? Loc.Instance.Get(ShowStatusFrame ? "Main_DisconnectNowLink" : "Main_ConnectNowLink");

    /// <summary>
    /// Адрес, на который встаёт туннель: вход WebSocket, когда туннель идёт через него, иначе объявленный конфигурацией.
    /// </summary>
    public string CardAddress
    {
        get
        {
            var fallback = UseWebSocket && WebSocketOffered ? WebSocketFront : Endpoint;
            return Linked.Address(fallback);
        }
    }

    /// <summary>
    /// Есть ли что показать под именем.
    /// </summary>
    public bool HasAddress => CardAddress.Length > 0;

    /// <summary>
    /// Сохранение транспорта строки: ставит владелец каталога, своей связи с агентом у строки нет.
    /// </summary>
    public Func<ConfigItemViewModel, Task<bool>>? SaveTransport { get; set; }

    /// <summary>
    /// Переключает прокси с плашки карточки.
    /// </summary>
    public IAsyncRelayCommand ToggleWebSocketCommand =>
        _toggleWebSocket ??= new AsyncRelayCommand(() => ToggleAsync(() => UseWebSocket = !UseWebSocket));

    /// <summary>
    /// Переключает роутер с плашки карточки.
    /// </summary>
    public IAsyncRelayCommand ToggleRouterCommand =>
        _toggleRouter ??= new AsyncRelayCommand(() => ToggleAsync(() => UseRouter = !UseRouter));

    /// <summary>
    /// Метки настроек карточки.
    /// </summary>
    public IReadOnlyList<CardTag> Tags
    {
        get
        {
            CardTag.Sync(_tags, Built());
            return _tags;
        }
    }

    private List<CardTag> Built()
    {
        var built = new List<CardTag>(3);
        if (Linked.Available)
        {
            var linked = Linked.CreateTag();
            built.Add(linked);
        }

        if (!Profile.SupportsTransportProxy)
        {
            return built;
        }

        var proxies = Loc.Instance.Get("Proxies_Title");
        built.Add(new(proxies, ProxyEnabled, ToggleProxyCommand));

        if (ConfigTransportViewModel.RouterVisible && OperatingSystem.IsAndroid())
        {
            built.Add(new(Loc.Instance.Get("Main_RouterTitle"), UseRouter, ToggleRouterCommand));
        }

        return built;
    }

    private CardTag BuildProfileTag()
    {
        var xray = Linked.ActiveProtocol ?? IsXray;
        return BuildProfileTag(xray);
    }

    internal static CardTag BuildProfileTag(bool xray)
    {
        var type = xray ? ProfileTag.Xray : ProfileTag.AmneziaWg;
        var caption = xray ? "Xray" : "AmneziaWG";
        return new CardTag(caption, true, plain: true) { Profile = type };
    }

    // Переворачивает режим и отправляет строку; отказ агента возвращает плашку на место.
    private async Task ToggleAsync(Action flip)
    {
        flip();
        if (SaveTransport is not { } save)
        {
            return;
        }

        if (!await save(this))
        {
            flip();
        }
    }

    /// <summary>
    /// Re-raises the localized computed labels after a language change.
    /// </summary>
    public virtual void RefreshLocalizedLabels()
    {
        Linked.RefreshWords();
        OnPropertyChanged(nameof(Tags));
        OnPropertyChanged(nameof(SubscriptionOffText));
        OnPropertyChanged(nameof(CardActionText));
        OnPropertyChanged(nameof(ProbeText));
        OnPropertyChanged(nameof(CardSpeedText));
        OnPropertyChanged(nameof(CardLossText));
        OnPropertyChanged(nameof(LinkSpeedText));
        OnPropertyChanged(nameof(LinkLossText));
        OnPropertyChanged(nameof(LinkChurnText));
    }

    /// <summary>
    /// Носит ли карточка свою рамку поверх общей: та, которую выбрали в каталоге. Рамка стоит на цели, пока
    /// её не увели, и уводит цель за собой, когда туннеля нет.
    /// </summary>
    public bool ShowCardFrame => IsPicked;

    /// <summary>
    /// Крутит ли круг дугу вместо значка: туннель на карточке поднимается или падает.
    /// </summary>
    public bool CardBusy => PowerState == 1;

    /// <summary>
    /// Светится ли круг подключения: туннель на карточке работает.
    /// </summary>
    public bool CardPowerOn => PowerState == 2 && !PowerSilent;

    /// <summary>
    /// Цвет кнопки работающего туннеля.
    /// </summary>
    public IBrush CardPowerBrush => CardPowerOn ? StatusLabels.ConnectedBrush : Brushes.White;

    /// <summary>
    /// Обводка круга: цвет переключения на переходе и у замолчавшего сервера, серая у выключенного.
    /// </summary>
    public IBrush CardPowerBorderBrush => PowerSilent ? _powerAmber : PowerState switch
    {
        2 => Brushes.Transparent,
        1 => _powerAmber,
        _ => _powerRing,
    };

    /// <summary>
    /// Значок и дуга: белые у работающего туннеля, цвета переключения на переходе, серые у выключенного.
    /// </summary>
    public IBrush CardPowerForeground => PowerSilent ? _powerAmber : PowerState switch
    {
        2 => Brushes.White,
        1 => _powerAmber,
        _ => _powerGlyph,
    };

    /// <summary>
    /// Цвет точки состояния: работающий туннель, переход, отказ, выключенный.
    /// </summary>
    public virtual IBrush CardStatusBrush => Status switch
    {
        ConnectionStatus.Connected => PowerSilent ? PowerAmber : StatusLabels.ConnectedBrush,
        ConnectionStatus.Connecting or ConnectionStatus.Disconnecting => PowerAmber,
        ConnectionStatus.Failed => _dead,
        _ => _idle,
    };

    // 0 - выключен, 1 - переход, 2 - подключено.
    private int PowerState => Status switch
    {
        ConnectionStatus.Connected => 2,
        ConnectionStatus.Connecting or ConnectionStatus.Disconnecting => 1,
        _ => 0,
    };

    // Туннель поднят, а сервер молчит: круг носит цвет переключения.
    private bool PowerSilent => PowerState == 2 && LinkSilent;

    // Whether the tunnel is set to use this configuration.
    [ObservableProperty]
    private bool _isSelected;

    // Whether the card is the one picked in the catalogue.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCardFrame))]
    private bool _isPicked;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(CardLossText))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    private ProbeOutcome _probeState = ProbeOutcome.Unknown;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    private int _probeMilliseconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    private bool _probing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(CardLossText))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    private int _probeLossPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkSpeedText))]
    [NotifyPropertyChangedFor(nameof(CardSpeedText))]
    private long _rxBitsPerSecond;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkSpeedText))]
    [NotifyPropertyChangedFor(nameof(CardSpeedText))]
    private long _txBitsPerSecond;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkChurnText))]
    private int _handshakesPerMinute;

    /// <summary>
    /// Whether the tunnel keeps re-establishing its session while nothing comes back through it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkChurnText))]
    private bool _linkChurning;

    /// <summary>
    /// How many sessions a minute the link burns; empty while it holds one.
    /// </summary>
    public string LinkChurnText => LinkChurning
        ? Loc.Instance.Get("Main_LinkChurn", HandshakesPerMinute)
        : string.Empty;

    /// <summary>
    /// What the running tunnel carries in both directions; names the absence while nothing runs.
    /// </summary>
    public string LinkSpeedText => LinkKnown
        ? SpeedFormat.Pair(RxBitsPerSecond, TxBitsPerSecond)
        : Loc.Instance.Get("Main_LinkSpeedUnknown");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkLossText))]
    [NotifyPropertyChangedFor(nameof(LinkLossy))]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(CardLossText))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    private int _linkLossPercent = LinkHealth.LossUnknown;

    // Longest run of the running tunnel's echoes lost one after another; 0 on every config that is not running.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LinkLossy))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    private int _linkLossStreak;

    // Round trip the running tunnel timed to its far end; -1 on every config that is not running.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    private int _linkRttMs = -1;

    /// <summary>
    /// Whether the running tunnel drops enough for it to be felt.
    /// </summary>
    public bool LinkLossy => LinkSteady && LinkHealth.LossKnown(LinkLossPercent) && LinkLossStreak >= LinkHealth.LossyStreak;

    /// <summary>
    /// The share of the tunnel's own probes that never came back; names the absence while nothing has answered.
    /// </summary>
    public string LinkLossText => LinkSteady && LinkHealth.LossKnown(LinkLossPercent)
        ? Loc.Instance.Get("Main_LinkLoss", LinkLossPercent)
        : Loc.Instance.Get("Main_LinkLossUnknown");

    /// <summary>
    /// Что несёт туннель на карточке: обе скорости коротко, «N/A» - пока туннеля нет.
    /// </summary>
    public string CardSpeedText => LinkKnown
        ? SpeedFormat.Compact(RxBitsPerSecond, TxBitsPerSecond)
        : Loc.Instance.Get("Main_ProbeUnknown");

    /// <summary>
    /// Потери на карточке: свои у работающего туннеля, замеренные эхом у остальных, «N/A» - пока мерить было
    /// нечего.
    /// </summary>
    public string CardLossText => CardLossKnown
        ? Loc.Instance.Get("Main_CardLoss", CardLossPercent)
        : Loc.Instance.Get("Main_ProbeUnknown");

    /// <summary>
    /// Цвет потерь на карточке: серый у чистого канала, предупреждающий - у ощутимых потерь.
    /// </summary>
    public IBrush CardLossBrush => CardLossKnown && (TunnelLossKnown ? LinkLossy : LinkHealth.Lossy(ProbeLossPercent)) ? _slow : _idle;

    // Потери, за которые отвечает работающий туннель.
    private bool TunnelLossKnown => LinkSteady && LinkHealth.LossKnown(LinkLossPercent);

    // Есть ли что показать в потерях: туннельное показание либо ответивший замер.
    private bool CardLossKnown => TunnelLossKnown || ProbeState == ProbeOutcome.Alive;

    // Показание потерь: туннельное впереди замеренного эхом.
    private int CardLossPercent => TunnelLossKnown ? LinkLossPercent : ProbeLossPercent;

    /// <summary>
    /// Whether the throughput reading is shown. Android keeps none: the tunnel there counts what its own relay
    /// carries, which is a share of the traffic and no measure of the link.
    /// </summary>
    public static bool SpeedShown => !OperatingSystem.IsAndroid();

    // Seconds since the running tunnel's peer last answered; -1 on every config that is not running.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProbeText))]
    [NotifyPropertyChangedFor(nameof(ProbeBrush))]
    [NotifyPropertyChangedFor(nameof(LinkSilent))]
    [NotifyPropertyChangedFor(nameof(LinkSpeedText))]
    [NotifyPropertyChangedFor(nameof(LinkLossText))]
    [NotifyPropertyChangedFor(nameof(LinkLossy))]
    [NotifyPropertyChangedFor(nameof(CardSpeedText))]
    [NotifyPropertyChangedFor(nameof(CardLossText))]
    [NotifyPropertyChangedFor(nameof(CardLossBrush))]
    [NotifyPropertyChangedFor(nameof(CardPowerBrush))]
    [NotifyPropertyChangedFor(nameof(CardPowerBorderBrush))]
    [NotifyPropertyChangedFor(nameof(CardPowerForeground))]
    [NotifyPropertyChangedFor(nameof(CardPowerOn))]
    private int _handshakeAgeSeconds = -1;

    /// <summary>
    /// Whether the row carries a throughput reading at all; the numbers themselves wait for a running tunnel.
    /// </summary>
    public bool ShowLinkSpeed => SpeedShown;

    // Whether the running tunnel has timed its own echo. It stands ahead of the echo to the endpoint: that one
    // travels the tunnel it is measuring once the session takes the default route, and the answer it never gets
    // would leave the running server the only card on the screen with no time on it.
    private bool LinkTimed => LinkKnown && LinkRttMs >= 0;

    // Whether the tunnel reports its own liveness, which beats an echo the server may be refusing to send.
    private bool LinkKnown => HandshakeAgeSeconds >= 0;

    // Показания, за которые отвечает канал: туннель на подъёме и на сносе теряет свои же пробы на перестройке
    // маршрутов, и потери тех секунд к серверу отношения не имеют.
    private bool LinkSteady => LinkKnown && !Transitioning;

    // Идёт обрыв: эхо работающего туннеля перестало возвращаться.
    private bool LinkOut => TunnelLossKnown && LinkLossPercent >= AllLost;

    /// <summary>
    /// Whether the running tunnel has heard nothing from this server for longer than a rekey window.
    /// </summary>
    public bool LinkSilent => !Transitioning && HandshakeAgeSeconds >= HandshakeAge.SilentSeconds;

    // Туннель поднимается или падает: его показания к серверу отношения не имеют.
    private bool Transitioning => Status is ConnectionStatus.Connecting or ConnectionStatus.Disconnecting;

    // Цвета круга подключения: те же, что у кнопки в шапке.
    private static readonly IBrush _powerAmber = new SolidColorBrush(Color.FromRgb(0xE0, 0x90, 0x2F));

    /// <summary>
    /// Цвет перехода и попыток.
    /// </summary>
    protected static IBrush PowerAmber => _powerAmber;
    private static readonly IBrush _powerRing = new SolidColorBrush(Color.FromRgb(0xD9, 0xDD, 0xE6));
    private static readonly IBrush _powerGlyph = new SolidColorBrush(Color.FromRgb(0x7B, 0x81, 0x8D));

    private static readonly IBrush _fast = new SolidColorBrush(Color.FromRgb(0x2A, 0x6F, 0xDB));
    private static readonly IBrush _slow = new SolidColorBrush(Color.FromRgb(0xC8, 0x7A, 0x00));
    private static readonly IBrush _dead = new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B));
    private static readonly IBrush _idle = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));

    /// <summary>
    /// Отклик сервера: время последнего замера, «нет ответа» у потерянной связи и «N/A», пока мерить было
    /// нечего. Замер живёт отдельно от туннеля и подключением не сбрасывается.
    /// </summary>
    public string ProbeText => HasProbeTime
        ? RoundTripText
        : ProbeUnreachable
        ? Loc.Instance.Get(ProbeState == ProbeOutcome.NoAddress ? "Main_ProbeNoAddress" : "Main_ProbeNoAnswer")
        : ProbeState == ProbeOutcome.Shielded
        ? Loc.Instance.Get("Main_ProbeShielded")
        : Loc.Instance.Get("Main_ProbeUnknown");

    /// <summary>
    /// Цвет отклика, он же у оценки рядом: красный только у потерянной связи, серый - пока данных нет.
    /// </summary>
    public IBrush ProbeBrush => Probing
        ? _idle
        : HasProbeTime
        ? VerdictBrush
        : ProbeUnreachable
        ? _dead
        : _idle;

    // Время замера: потери стоят своим полем рядом.
    private string RoundTripText => Loc.Instance.Get("Main_ProbeMilliseconds", ProbeRoundTrip);

    // Время, которое стоит на карточке: своё у работающего туннеля, иначе последний замер эндпоинта.
    private int ProbeRoundTrip => LinkTimed ? LinkRttMs : ProbeMilliseconds;

    // Есть ли что показать: идущий замер и молчащий туннель времени не дают.
    private bool HasProbeTime => !Probing && !LinkSilent && !LinkOut && (LinkTimed || ProbeState == ProbeOutcome.Alive);

    private bool ProbeUnreachable => !Transitioning && (LinkSilent || LinkOut || EndpointUnreachable);

    private bool EndpointUnreachable => !LinkKnown && !(IsXray && Status == ConnectionStatus.Connected)
        && ProbeState is ProbeOutcome.NoAnswer or ProbeOutcome.NoAddress;

    // Отклик, который уже чувствуется: потери или время сверх границы.
    private bool ProbeSlow => ProbeLossy || ProbeRoundTrip > SteadyMs;

    // Потери, из-за которых ответ перестаёт считаться хорошим.
    private bool ProbeLossy => LinkTimed ? LinkLossy : ProbeLossPercent >= LossyPercent;

    // Один цвет на число отклика и его оценку.
    private IBrush VerdictBrush => ProbeSlow ? _slow : _fast;

    // Граница оценки отклика.
    private const int SteadyMs = 200;

    // Доля потерь туннеля, при которой его эхо не возвращается вовсе.
    private const int AllLost = 100;

    // Loss at which a server that still answers is no better than one that does not.
    private const int LossyPercent = 40;
}
