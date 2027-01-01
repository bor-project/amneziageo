using System.ComponentModel;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using Avalonia.Threading;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Top-level composer: hosts the per-screen view-models (connection / config / routing / sources /
/// logs / general), owns the settings-section rail, and fans the agent snapshot out to each screen.
/// </summary>
internal sealed partial class MainWindowViewModel : ViewModelBase
{
    internal const int InitialStatusTimeoutSeconds = 10;

    private readonly IAgentConnection _connection;
    private readonly UiPreferences _prefs;
    private IDisposable? _initialStatusTimer;

    [ObservableProperty]
    private bool _initialStatusTimedOut;

    // The footer reconnect prompt was put off; a new restart requirement or the next section save brings it back.
    private bool _reconnectDeferred;

    /// <summary>
    /// Whether the app is showing a window ("settings") or running a windowless background update ("none"),
    /// carried into the installer as UPDATEORIGIN.
    /// </summary>
    public string CurrentSurface { get; set; } = "settings";

    /// <summary>
    /// The open view as a resume token ("home" or "settings/&lt;section&gt;"), carried into the installer as
    /// UPDATEVIEW so the relaunch after a self-update lands where the user left off.
    /// </summary>
    public string CurrentView => Nav == "settings" ? "settings/" + SettingsSection : "home";

    /// <summary>
    /// In-window view: "home" (connect screen) or "settings" (section console). The gear opens settings, the
    /// back arrow returns home.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsHome))]
    [NotifyPropertyChangedFor(nameof(IsSettings))]
    [NotifyPropertyChangedFor(nameof(ShowRail))]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    [NotifyPropertyChangedFor(nameof(ShowSplitter))]
    [NotifyPropertyChangedFor(nameof(AppUpdateBannerVisible))]
    [NotifyPropertyChangedFor(nameof(ReconnectPromptInSection))]
    [NotifyPropertyChangedFor(nameof(ShowReconnectBar))]
    private string _nav = "home";

    private bool _probeWindowShown = true;

    /// <summary>
    /// Current window width, fed from the view; drives the compact / wide layout switch.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompact))]
    [NotifyPropertyChangedFor(nameof(ShowHeaderName))]
    [NotifyPropertyChangedFor(nameof(CenterHeaderDownload))]
    [NotifyPropertyChangedFor(nameof(ShowRail))]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    [NotifyPropertyChangedFor(nameof(ShowSplitter))]
    [NotifyPropertyChangedFor(nameof(ReconnectPromptInSection))]
    [NotifyPropertyChangedFor(nameof(ShowReconnectBar))]
    private double _windowWidth = 987;

    /// <summary>
    /// In compact mode, whether a section detail is open (true) or the section rail is shown (false).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRail))]
    [NotifyPropertyChangedFor(nameof(ShowContent))]
    [NotifyPropertyChangedFor(nameof(ReconnectPromptInSection))]
    [NotifyPropertyChangedFor(nameof(ShowReconnectBar))]
    private bool _settingsDetailOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHomePicker))]
    [NotifyPropertyChangedFor(nameof(ShowHomeFleet))]
    private bool _hasConfigs;

    // Whether the machine keeps several tunnels at once; the screens the mode adds read it.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHomePicker))]
    [NotifyPropertyChangedFor(nameof(ShowHomeFleet))]
    private bool _multiServer;

    // Держит ли набор один сервер: с ним главный экран стоит тот же, что на машине с одним туннелем.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHomePicker))]
    [NotifyPropertyChangedFor(nameof(ShowHomeFleet))]
    private bool _fleetSolo = true;

    /// <summary>
    /// Стоит ли на главном экране выбор одного сервера.
    /// </summary>
    public bool ShowHomePicker => HasConfigs && (!MultiServer || FleetSolo);

    /// <summary>
    /// Стоит ли на главном экране список набора.
    /// </summary>
    public bool ShowHomeFleet => HasConfigs && MultiServer && !FleetSolo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSettingsConfig))]
    [NotifyPropertyChangedFor(nameof(IsSettingsRouting))]
    [NotifyPropertyChangedFor(nameof(IsSettingsProxies))]
    [NotifyPropertyChangedFor(nameof(IsSettingsConnections))]
    [NotifyPropertyChangedFor(nameof(IsSettingsGeneral))]
    [NotifyPropertyChangedFor(nameof(IsSettingsSources))]
    [NotifyPropertyChangedFor(nameof(IsSettingsProbe))]
    [NotifyPropertyChangedFor(nameof(IsSettingsLogs))]
    [NotifyPropertyChangedFor(nameof(IsSettingsLegal))]
    [NotifyPropertyChangedFor(nameof(AppUpdateBannerVisible))]
    [NotifyPropertyChangedFor(nameof(ReconnectPromptInSection))]
    [NotifyPropertyChangedFor(nameof(ShowReconnectBar))]
    private string _settingsSection = "config";

    // Стоят ли поверх окна условия, которые ещё не приняты.
    [ObservableProperty]
    private bool _showTermsGate;

    // Текст другой программы, который ждёт принятых условий.
    private string? _outsideImport;

    /// <summary>
    /// ctor
    /// </summary>
    public MainWindowViewModel(
        IAgentConnection connection,
        UiPreferences prefs,
        GeneralViewModel? general = null)
    {
        _connection = connection;
        _prefs = prefs;
        Diagnostics = new DiagnosticsViewModel(connection, AppFeatures.MultiServer
            ? new FleetLogsViewModel(this, connection, prefs)
            : new LogsViewModel(this, connection, prefs));
        General = general ?? new GeneralViewModel(connection, prefs);
        General.AttachHost(this);
        Config = AppFeatures.MultiServer
            ? new FleetConfigViewModel(this, connection)
            : new ConfigViewModel(this, connection);
        Routing = AppFeatures.MultiServer
            ? new FleetRoutingViewModel(this, connection, prefs)
            : new RoutingViewModel(this, connection, prefs);
        Proxies = new TransportProxiesViewModel(this, connection, prefs);
        Connections = AppFeatures.MultiServer
            ? new FleetConnectionsViewModel(connection)
            : new ConnectionsViewModel(connection);
        Home = AppFeatures.MultiServer
            ? new FleetConnectionViewModel(this, connection, prefs)
            : new ConnectionViewModel(this, connection, prefs);
        Sources = new SourcesViewModel(connection, () => { _ = Routing.RoutingEditor?.RefreshSuggestionsAsync(); });
        Probe = new ProbeSettingsViewModel(connection, prefs);
        Gate = new LegalViewModel(prefs);
        Legal = new LegalViewModel(prefs);
        _showTermsGate = !LegalTexts.Accepted(prefs);
        // Seed backing field from prefs without echoing OnChanged.
        _settingsSection = prefs.SettingsSection == "proxies" ? "config" : prefs.SettingsSection;
        UpdateActiveSection();
        General.PropertyChanged += OnGeneralPropertyChanged;
        Config.PropertyChanged += OnSectionBarChanged;
        Routing.PropertyChanged += OnSectionBarChanged;
        Proxies.PropertyChanged += OnSectionBarChanged;
        if (general is null)
        {
            _connection.Connected += OnConnected;
            _connection.Disconnected += OnDisconnected;
            _connection.SnapshotReceived += OnSnapshot;
            if (_connection is IVpnCatalogSource catalogs)
            {
                catalogs.VpnCatalogUpdated += OnVpnCatalogUpdated;
            }
        }
    }

    /// <summary>
    /// The connection used to talk to the agent.
    /// </summary>
    public IAgentConnection Connection => _connection;

    /// <summary>
    /// Home screen: the connection card, tray-icon colour, and the notice banner.
    /// </summary>
    public ConnectionViewModel Home { get; }

    /// <summary>
    /// The home screen of the mode, where it is the one built; nothing on a machine that keeps one tunnel.
    /// </summary>
    public FleetConnectionViewModel? HomeFleet => Home as FleetConnectionViewModel;

    /// <summary>
    /// The catalogue of the mode, where it is the one built; nothing on a machine that keeps one tunnel.
    /// </summary>
    public FleetConfigViewModel? ConfigFleet => Config as FleetConfigViewModel;

    /// <summary>
    /// Набор способов «Добавить» / «Экспорт», показанный шторкой поверх всего экрана.
    /// </summary>
    public ActionSheetViewModel Sheet { get; } = new();

    /// <summary>
    /// Diagnostics screen: the agent log and the runtime configuration.
    /// </summary>
    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>
    /// General screen: theme, language, version, and app self-update.
    /// </summary>
    public GeneralViewModel General { get; }

    /// <summary>
    /// Config screen: the shared configuration catalogue and its editors.
    /// </summary>
    public ConfigViewModel Config { get; }

    /// <summary>
    /// Routing screen.
    /// </summary>
    public RoutingViewModel Routing { get; }

    public TransportProxiesViewModel Proxies { get; }

    /// <summary>
    /// Connections screen: the tunnel settings, the proxy and the access point.
    /// </summary>
    public ConnectionsViewModel Connections { get; }

    /// <summary>
    /// Geo sources screen.
    /// </summary>
    public SourcesViewModel Sources { get; }

    /// <summary>
    /// Probe screen: the service the speed is measured against.
    /// </summary>
    public ProbeSettingsViewModel Probe { get; }

    /// <summary>
    /// Условия на экране первого запуска.
    /// </summary>
    public LegalViewModel Gate { get; }

    /// <summary>
    /// Текст, открытый из «О приложении».
    /// </summary>
    public LegalViewModel Legal { get; }

    /// <summary>
    /// Whether the home (connect) view is shown.
    /// </summary>
    public bool IsHome => Nav == "home";

    /// <summary>
    /// Whether the settings view is shown (opened via the gear button).
    /// </summary>
    public bool IsSettings => Nav == "settings";

    /// <summary>
    /// Whether the shell offers an in-app exit; false where the window frame already closes it.
    /// </summary>
    public bool CanExit => AppExitHost.IsAvailable;

    /// <summary>
    /// Whether the window is narrow enough for the compact single-column drilldown.
    /// </summary>
    public bool IsCompact => WindowWidth < UiLayout.CompactWidth;

    /// <summary>
    /// Whether the settings section rail is shown: always in wide mode, and in compact mode only when no section
    /// detail is open.
    /// </summary>
    public bool ShowRail => IsSettings && (!IsCompact || !SettingsDetailOpen);

    /// <summary>
    /// Whether the settings content pane is shown: always in wide mode, and in compact mode only when a section
    /// detail is open.
    /// </summary>
    public bool ShowContent => IsSettings && (!IsCompact || SettingsDetailOpen);

    /// <summary>
    /// Whether the rail / content splitter is shown (wide mode only).
    /// </summary>
    public bool ShowSplitter => IsSettings && !IsCompact;

    public bool IsSettingsConfig => SettingsSection == "config";

    public bool IsSettingsRouting => SettingsSection == "routing";

    public bool IsSettingsProxies => SettingsSection == "proxies";

    public bool IsSettingsConnections => SettingsSection == "connections";

    public bool IsSettingsGeneral => SettingsSection == "general";

    public bool IsSettingsLogs => SettingsSection == "logs";

    public bool IsSettingsSources => SettingsSection == "sources";

    public bool IsSettingsProbe => SettingsSection == "probe";

    public bool IsSettingsLegal => SettingsSection == "legal";

    /// <summary>
    /// Whether the floating app-update banner shows. Hidden only on the settings General page, which already
    /// carries the update section (#186); shown on home and every other settings section. A television carries
    /// the offer in the home column instead: a floating strip has nothing a remote can reach.
    /// </summary>
    public bool AppUpdateBannerVisible => General.UpdateBannerVisible
        && !UiPlatform.IsTelevision
        && !General.DownloadActive
        && !(IsSettings && IsSettingsGeneral);

    /// <summary>
    /// Whether the header carries the running download in place of the app name. A television keeps the name:
    /// its offer lives in the home column.
    /// </summary>
    public bool HeaderDownloadVisible => General.DownloadActive && !UiPlatform.IsTelevision;

    public bool CenterHeaderDownload => IsCompact && HeaderDownloadVisible;

    /// <summary>
    /// Whether the settings header shows the app name: the wide layout with no download running, where the platform
    /// keeps the name in the header.
    /// </summary>
    public bool ShowHeaderName => UiPlatform.HeaderNamesApp && !IsCompact && !HeaderDownloadVisible;

    /// <summary>
    /// Whether the home header shows the app name: no download running, where the platform keeps the name in the
    /// header.
    /// </summary>
    public bool ShowHomeName => UiPlatform.HeaderNamesApp && !HeaderDownloadVisible;

    /// <summary>
    /// Whether the home column carries the update offer itself. Television only; its row opens the sheet that
    /// confirms or drops the update.
    /// </summary>
    public bool ShowHomeUpdate => General.UpdateBannerVisible && UiPlatform.IsTelevision;

    /// <summary>
    /// Whether a step back still has something to close inside the settings screen: an open card, an export /
    /// import sub-view, the geo sources page or a compact detail. With nothing left the step leaves settings
    /// for home.
    /// </summary>
    public bool SettingsStepsBack => IsSettings
        && (SettingsSection switch
            {
                "config" => Config.IsSectionImport || Config.IsConfigManage || Config.ShowHistory,
                "routing" => Routing.IsSectionImport || Routing.EditRoutingList is not null,
                "proxies" => Proxies.ShowEditor || Proxies.IsLoading || Proxies.IsScoped,
                _ => false,
            }
            || IsSettingsSources
            || IsSettingsProbe
            || IsSettingsLegal
            || (IsCompact && SettingsDetailOpen));

    /// <summary>
    /// Whether the reconnect offer belongs in the section footer: the editable sections carry it there.
    /// </summary>
    public bool ReconnectPromptInSection => ShowContent && SettingsSection is "config" or "routing" or "proxies";

    /// <summary>
    /// Whether the section footer offers the reconnect that applies the saved settings: it takes the strip once
    /// the Save bar leaves it, and stays away while another edit is open or the offer was put off.
    /// </summary>
    public bool ShowReconnectBar => Home.RestartPending
        && !_reconnectDeferred
        && ReconnectPromptInSection
        && !Config.ShowSaveBar
        && !Routing.ShowSaveBar
        && !Proxies.ShowSaveBar;

    /// <summary>
    /// Re-arms the footer reconnect offer, so a save asks again after an earlier one was put off.
    /// </summary>
    public void ArmReconnectPrompt()
    {
        _reconnectDeferred = false;
        OnPropertyChanged(nameof(ShowReconnectBar));
    }

    /// <summary>
    /// Re-gates the footer reconnect offer after the agent's restart flag changes; a fresh requirement re-arms it.
    /// </summary>
    public void NotifyRestartPendingChanged(bool pending)
    {
        if (pending)
        {
            _reconnectDeferred = false;
        }

        OnPropertyChanged(nameof(ShowReconnectBar));
    }

    // Footer offer: put the reconnect off, leaving the settings saved but unapplied.
    [RelayCommand]
    private void DismissReconnect()
    {
        _reconnectDeferred = true;
        OnPropertyChanged(nameof(ShowReconnectBar));
    }

    /// <summary>
    /// Starts the agent connection.
    /// </summary>
    public void Start()
    {
        _connection.Start();
    }

    /// <summary>
    /// Returns the names of the configurations currently known.
    /// </summary>
    public IReadOnlyList<string> ConfigNames()
    {
        return Config.ConfigNames;
    }

    [RelayCommand]
    private void NavHome()
    {
        Nav = "home";
        Home.SyncActiveConfigChoice();
        Home.ProbeOnHomeShown();
        Config.AbandonCreate();
        Routing.AbandonCreate();
        Routing.LeaveSection();
        Proxies.LeaveSection();
        RefreshSettingsActivity();
    }

    // Back arrow: сначала шаг внутри открытого раздела, затем в компакте к списку разделов, иначе домой.
    [RelayCommand]
    private void NavBack()
    {
        if (IsSettings && SectionSteppedBack())
        {
            return;
        }

        // Источники гео открываются ссылкой из маршрутизации и возвращают туда же.
        if (IsSettings && IsSettingsSources)
        {
            SettingsSection = "routing";
            RefreshSettingsActivity();
            return;
        }

        // Замер открывается ссылкой из журнала пробы и возвращает туда же.
        if (IsSettings && IsSettingsProbe)
        {
            SettingsSection = "logs";
            RefreshSettingsActivity();
            return;
        }

        // Текст открывается ссылкой из «О приложении» и возвращает туда же.
        if (IsSettings && IsSettingsLegal)
        {
            SettingsSection = "general";
            RefreshSettingsActivity();
            return;
        }

        if (IsCompact && SettingsDetailOpen)
        {
            SettingsDetailOpen = false;
            RefreshSettingsActivity();
            return;
        }

        NavHome();
    }

    // Экран экспорта и черновик импорта возвращают туда, откуда открыты.
    private bool SectionSteppedBack() => SettingsSection switch
    {
        "config" => Config.TryNavigateBack(),
        "routing" => Routing.TryNavigateBack(),
        "proxies" => Proxies.TryNavigateBack(),
        _ => false,
    };

    /// <summary>
    /// Opens the settings General section, where the app-update status line lives, so a windowless update that
    /// ended in a failure surfaces its reason instead of a bare home screen (#22).
    /// </summary>
    public void ShowUpdateStatus()
    {
        SettingsSection = "general";
        SettingsDetailOpen = true;
        Nav = "settings";
    }

    public void ShowNetworkRepair()
    {
        if (!Home.ShowNetworkRepairLink)
        {
            return;
        }

        if (!General.IsGeneralMain)
        {
            General.CloseBundleCommand.Execute(null);
        }

        RestoreView("settings/general");
    }

    /// <summary>
    /// Opens the update source settings.
    /// </summary>
    public void ShowUpdateSources()
    {
        SettingsSection = "connections";
        SettingsDetailOpen = true;
        Nav = "settings";
    }

    /// <summary>
    /// Reopens the view the app was left on before a self-update, from the CurrentView token it handed the
    /// installer. Home is the default, so only a settings token moves anywhere; an unknown section is ignored.
    /// </summary>
    public void RestoreView(string view)
    {
        if (!view.StartsWith("settings", StringComparison.Ordinal))
        {
            return;
        }

        var slash = view.IndexOf('/');
        var section = slash > 0 ? view[(slash + 1)..] : string.Empty;
        if (section is "config" or "routing" or "proxies" or "connections" or "general" or "sources" or "logs" or "probe" or "legal")
        {
            SettingsSection = section;
        }

        SettingsDetailOpen = true;
        Nav = "settings";
        SelectSectionDefault(SettingsSection);
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает конфигурации на секции импорта, для перехода из профилей без конфигураций.
    /// </summary>
    public void ShowConfigImport()
    {
        Nav = "settings";
        SettingsSection = "config";
        SettingsDetailOpen = true;
        Config.EnterImportSection();
    }

    /// <summary>
    /// Открывает управление источниками гео.
    /// </summary>
    public void ShowGeoSources()
    {
        Nav = "settings";
        SettingsSection = "sources";
        SettingsDetailOpen = true;
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает раздел маршрутизации.
    /// </summary>
    public void ShowRouting()
    {
        Nav = "settings";
        SettingsSection = "routing";
        SettingsDetailOpen = true;
        Routing.EnterSection();
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает готовые наборы правил.
    /// </summary>
    public void ShowRoutingPresets()
    {
        ShowRouting();
        Routing.EnterPresets();
    }

    /// <summary>
    /// Открывает настройки замера.
    /// </summary>
    public void ShowProbeSettings()
    {
        Nav = "settings";
        SettingsSection = "probe";
        SettingsDetailOpen = true;
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает текст из «О приложении».
    /// </summary>
    public void ShowLegal(string document)
    {
        Legal.Document = document;
        Nav = "settings";
        SettingsSection = "legal";
        SettingsDetailOpen = true;
        RefreshSettingsActivity();
    }

    // Закрывает оболочку. Туннель не трогаем: он живёт своим сервисом и переживает закрытие интерфейса.
    [RelayCommand]
    private void Exit()
    {
        AppExitHost.Exit();
    }

    // Принятие условий открывает окно и запросы, которые его ждали.
    [RelayCommand]
    private void AcceptTerms()
    {
        LegalTexts.Accept(_prefs, DateTime.Now);
        ShowTermsGate = false;
        General.TermsAccepted();
        Gate.Refresh();
        Legal.Refresh();
    }

    // Отказ от условий закрывает окно; туннель живёт своей службой.
    [RelayCommand]
    private void DeclineTerms()
    {
        if (AppExitHost.IsAvailable)
        {
            AppExitHost.Exit();
            return;
        }

        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
    }

    /// <summary>
    /// Открывает каталог серверов с главного экрана.
    /// </summary>
    public void ShowConfigs()
    {
        Nav = "settings";
        SettingsSection = "config";
        SettingsDetailOpen = true;
        Config.EnterSection();
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает настройки на секции конфигураций под добавление, начатое с главного экрана. Способ выбран там же,
    /// поэтому черновик уже несёт источник.
    /// </summary>
    public void OpenConfigImport()
    {
        Nav = "settings";
        SettingsSection = "config";
        SettingsDetailOpen = true;
        Config.EnterImportSection();
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Открывает настройки конфигураций на черновике под текст, переданный другой программой: камерой, браузером.
    /// </summary>
    public void ImportFromOutside(string text)
    {
        if (ShowTermsGate)
        {
            _outsideImport = text;
            return;
        }

        var unsaved = UnsavedPlaces();
        if (unsaved.Count > 0)
        {
            Sheet.Show(
                Loc.Instance.Get("Main_OutsideImportTitle"),
                Loc.Instance.Get("Main_OutsideImportUnsaved", string.Join(", ", unsaved)),
                [
                    new ActionOption(Loc.Instance.Get("Main_OutsideImportOpen"), () => Glyphs.Download, () => OpenOverUnsaved(text)),
                    new ActionOption(Loc.Instance.Get("Main_OutsideImportBack"), () => Glyphs.Pencil, BackToUnsaved),
                ]);
            return;
        }

        OpenOutsideImport(text);
    }

    // Открывает черновик под пришедший текст.
    private void OpenOutsideImport(string text)
    {
        Nav = "settings";
        SettingsSection = "config";
        SettingsDetailOpen = true;
        Config.ImportFromOutside(text);
        RefreshSettingsActivity();
    }

    // Сбрасывает несохранённое всех разделов и открывает пришедший текст.
    private void OpenOverUnsaved(string text)
    {
        if (Config.HasUnsavedChanges)
        {
            Config.CancelSectionCommand.Execute(null);
        }

        if (Routing.HasUnsavedChanges)
        {
            Routing.CancelSectionCommand.Execute(null);
        }

        if (Proxies.HasUnsavedChanges)
        {
            Proxies.CancelSectionCommand.Execute(null);
        }

        if (Connections.HotspotDirty)
        {
            Connections.CancelSectionCommand.Execute(null);
        }

        OpenOutsideImport(text);
    }

    // Ведёт к разделу с несохранённым, пришедший текст не открывает.
    private void BackToUnsaved()
    {
        var section = SectionHasUnsaved(SettingsSection)
            ? SettingsSection
            : new[] { "config", "routing", "proxies", "connections" }.FirstOrDefault(SectionHasUnsaved);
        if (section is null)
        {
            return;
        }

        Nav = "settings";
        SettingsSection = section;
        SettingsDetailOpen = true;
    }

    // Разделы с несохранённым и имена несохранённого в них.
    private List<string> UnsavedPlaces()
    {
        var places = new List<string>();
        if (Config.HasUnsavedChanges)
        {
            places.Add(Place("Main_RailConfigTitle", Config.UnsavedName));
        }

        if (Routing.HasUnsavedChanges)
        {
            places.Add(Place("Main_RailRoutingTitle", Routing.UnsavedName));
        }

        if (Proxies.HasUnsavedChanges)
        {
            places.Add(Place("Proxies_Title", Proxies.UnsavedName));
        }

        if (Connections.HotspotDirty)
        {
            places.Add(Place("Main_RailConnectionsTitle", Loc.Instance.Get("General_HotspotEnabled")));
        }

        return places;
    }

    // Есть ли несохранённое в разделе настроек.
    private bool SectionHasUnsaved(string section) => section switch
    {
        "config" => Config.HasUnsavedChanges,
        "routing" => Routing.HasUnsavedChanges,
        "proxies" => Proxies.HasUnsavedChanges,
        "connections" => Connections.HotspotDirty,
        _ => false,
    };

    // Раздел и имя в нём одной строкой.
    private static string Place(string section, string name) =>
        name.Length == 0 ? Loc.Instance.Get(section) : $"{Loc.Instance.Get(section)} · {name}";

    // Принятые условия пускают текст, который их ждал.
    partial void OnShowTermsGateChanged(bool value)
    {
        if (!value && _outsideImport is { } text)
        {
            _outsideImport = null;
            ImportFromOutside(text);
        }
    }

    // Резолвит отказ агента в текст: агент шлёт ключи локализации, а не фразы.
    private static string Describe(IpcAck ack) =>
        IpcMessage.TryParse(ack.Message, out var key, out var args) ? Loc.Instance.Get(key, args) : ack.Message;

    [RelayCommand]
    private void NavSettings()
    {
        // Compact mode opens on the section rail; the wide layout shows the rail and content together.
        SettingsDetailOpen = false;
        if (SettingsSection == "proxies" && !Proxies.IsScoped)
        {
            SettingsSection = "config";
        }
        Nav = "settings";

        // Re-entering settings lands on the persisted section without a section-change event, so seed its
        // selection here too.
        SelectSectionDefault(SettingsSection);
        RefreshSettingsActivity();
    }

    [RelayCommand]
    private void OpenHomeProxy()
    {
        if (Home.ActiveConfig is not { Profile.SupportsTransportProxy: true } config)
        {
            return;
        }

        Config.OpenConfigFor(config.Name);
        if (Config.ConfigTransport is { } transport)
        {
            ShowConfigProxies(transport, returnHome: true);
        }
    }

    public void ShowTransportProxy(ProxyReference reference, string? returnConfig)
    {
        Nav = "settings";
        _openingTransportProxy = true;
        try
        {
            SettingsSection = "proxies";
        }
        finally
        {
            _openingTransportProxy = false;
        }

        SettingsDetailOpen = true;
        _ = Proxies.OpenReferenceAsync(reference, returnConfig);
    }

    public void ShowConfigProxies(ConfigTransportViewModel context, bool returnHome = false)
    {
        Nav = "settings";
        _openingTransportProxy = true;
        try
        {
            SettingsSection = "proxies";
        }
        finally
        {
            _openingTransportProxy = false;
        }

        Proxies.OpenForConfiguration(context, returnHome);
        SettingsDetailOpen = true;
        OnPropertyChanged(nameof(SettingsStepsBack));
    }

    public void ReturnFromTransportProxy(string config)
    {
        Nav = "settings";
        _returningFromTransportProxy = true;
        try
        {
            SettingsSection = "config";
        }
        finally
        {
            _returningFromTransportProxy = false;
        }

        SettingsDetailOpen = true;
        if (Config.OpenConfig != config && Config.Configs.Any(one => one.Name == config))
        {
            Config.OpenConfigFor(config);
        }

        (config.Length == 0 ? Config.SectionTransport : Config.ConfigTransport)?.ReturnFromProxy();
    }

    private bool _returningFromTransportProxy;
    private bool _openingTransportProxy;

    private void SelectSectionDefault(string section)
    {
        if (section == "proxies")
        {
            Proxies.EnterSection();
        }

        if (section == "routing")
        {
            Routing.EnterSection();
        }
        else if (section == "config" && !_returningFromTransportProxy)
        {
            Config.EnterSection();
        }
    }

    [RelayCommand]
    private void SelectSettings(string section)
    {
        // Pressing the section already on screen steps back inside it, and in compact mode collapses to the rail.
        if (ShowContent && SettingsSection == section)
        {
            if (!SectionSteppedBack() && IsCompact)
            {
                SettingsDetailOpen = false;
                RefreshSettingsActivity();
            }

            return;
        }

        SettingsSection = section;
        // Compact mode drills into the section detail; wide mode ignores this and swaps content in place.
        SettingsDetailOpen = true;
        // Reselecting the already-selected section fires no section-change event, so activate here too.
        RefreshSettingsActivity();
    }

    /// <summary>
    /// Даёт окну отдыхать, пока его нет на экране, и возвращает его работу вместе с ним.
    /// </summary>
    public void WindowShown(bool shown)
    {
        ProbeWindowShown(shown);
        Home.Seen(shown);
        Home.WatchNetwork(shown);
        Diagnostics.Logs.Rest(!shown);
        if (shown)
        {
            HiddenTimers.Resume();
        }
        else
        {
            HiddenTimers.Pause();
        }
    }

    /// <summary>
    /// Reports a delay after user input.
    /// </summary>
    public async Task LogUiStallAsync(string message)
    {
        try
        {
            await _connection.LogUiStallAsync(message).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    // The logs viewer's heartbeat re-reads and its initial file listing run only while its content is actually
    // shown: its section is selected in settings, and in compact mode only once drilled into the detail (the
    // rail hides the content). Recompute after every entry that lands there, including those with no
    // section-change event: a restored section on open, or reselecting the already-selected section.
    private void RefreshSettingsActivity()
    {
        Diagnostics.SetActive(Nav == "settings" && SettingsSection == "logs" && (!IsCompact || SettingsDetailOpen));
        RefreshProbeActive();
    }

    private void RefreshProbeActive()
    {
        Probe.SetActive(_probeWindowShown && ShowContent && SettingsSection == "probe");
    }

    internal void ProbeWindowShown(bool shown)
    {
        _probeWindowShown = shown;
        RefreshProbeActive();
    }

    // Opening settings re-reads the source state: the agent keeps it in the store, not on its heap.
    partial void OnNavChanged(string value)
    {
        if (value == "settings")
        {
            _ = _connection.SendCommandAsync(new IpcCommand(IpcContract.OpRefreshSources, []));
        }

        RefreshProbeActive();
    }

    // Persist the selected settings section (#51) whenever it changes.
    partial void OnSettingsSectionChanged(string value)
    {
        _prefs.SettingsSection = value;
        _prefs.Save();
        UpdateActiveSection();

        // Changing section disarms any pending delete confirmation AND clears any blocked-delete reason line in
        // the section being left, so a stale red error does not linger on return (#3/#4).
        Config.ConfigDeletePending = false;
        Routing.RoutingDeletePending = false;
        Proxies.DeletePending = false;
        if (Routing.RoutingEditor is { } editor)
        {
            editor.ClearPending = false;
        }

        Config.ConfigDeleteStatus = string.Empty;
        Routing.RoutingDeleteStatus = string.Empty;

        // Leaving config discards an in-progress new-config draft (and stops its scanner).
        if (value != "config" && !_openingTransportProxy)
        {
            Config.AbandonCreate();
        }

        // Leaving routing discards an in-progress import draft (and stops its scanner) and drops the geo entries
        // fetched into the rule list.
        if (value != "routing")
        {
            Routing.AbandonCreate();
            Routing.LeaveSection();
        }

        if (value != "proxies")
        {
            Proxies.LeaveSection();
        }

        // Opening the log section loads the on-disk files at once, rather than waiting for the next heartbeat.
        RefreshSettingsActivity();

        // Nothing open in the section being entered: fall back to the first available list / config.
        SelectSectionDefault(value);
    }

    // Push the active-section flag to the config / routing screens so their footer Save bar shows only for
    // the section on screen.
    private void UpdateActiveSection()
    {
        Config.IsActiveSection = SettingsSection == "config";
        Routing.IsActiveSection = SettingsSection == "routing";
        Proxies.IsActiveSection = SettingsSection == "proxies";
        Connections.IsActiveSection = SettingsSection == "connections";
    }

    private void OnGeneralPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GeneralViewModel.UpdateBannerVisible))
        {
            OnPropertyChanged(nameof(AppUpdateBannerVisible));
            OnPropertyChanged(nameof(ShowHomeUpdate));
        }

        if (e.PropertyName == nameof(GeneralViewModel.RoutingWarnings))
        {
            Routing.ApplyWarnings();
        }

        if (e.PropertyName == nameof(GeneralViewModel.DownloadActive))
        {
            OnPropertyChanged(nameof(AppUpdateBannerVisible));
            OnPropertyChanged(nameof(HeaderDownloadVisible));
            OnPropertyChanged(nameof(CenterHeaderDownload));
            OnPropertyChanged(nameof(ShowHeaderName));
            OnPropertyChanged(nameof(ShowHomeName));
        }
    }

    // Re-gate the footer reconnect offer when a section's Save bar takes or frees the strip.
    private void OnSectionBarChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ConfigViewModel.ShowSaveBar) or nameof(ConfigViewModel.ShowHistory)
            or nameof(TransportProxiesViewModel.ShowEditor) or nameof(TransportProxiesViewModel.IsLoading)
            or nameof(TransportProxiesViewModel.IsScoped))
        {
            OnPropertyChanged(nameof(ShowReconnectBar));
            OnPropertyChanged(nameof(SettingsStepsBack));
        }
    }

    // Push the compact-layout flag to every section screen so their rows restack for the narrow window, and
    // re-gate the card frames the shared styles draw.
    partial void OnWindowWidthChanged(double value)
    {
        UiLayout.Instance.Apply(value);

        var compact = value < UiLayout.CompactWidth;
        Config.IsCompact = compact;
        Routing.IsCompact = compact;
        Connections.IsCompact = compact;
        Sources.IsCompact = compact;
        Diagnostics.IsCompact = compact;
        Diagnostics.IsSlim = UiLayout.Instance.IsSlim;
        General.IsCompact = compact;

        // A width flip can reveal or hide the logs content (compact rail vs wide content), so re-evaluate.
        RefreshSettingsActivity();
    }

    internal void StartInitialStatusWait(Func<Action, TimeSpan, IDisposable>? schedule = null)
    {
        if (Home.IsReady || InitialStatusTimedOut || _initialStatusTimer is not null)
        {
            return;
        }

        var delay = TimeSpan.FromSeconds(InitialStatusTimeoutSeconds);
        _initialStatusTimer = schedule?.Invoke(OnInitialStatusTimeout, delay) ?? DispatcherTimer.RunOnce(OnInitialStatusTimeout, delay);
    }

    internal void StopInitialStatusWait()
    {
        _initialStatusTimer?.Dispose();
        _initialStatusTimer = null;
    }

    private void OnInitialStatusTimeout()
    {
        StopInitialStatusWait();
        if (!Home.IsReady)
        {
            InitialStatusTimedOut = true;
            ClientLog.Warning($"No initial agent status in {InitialStatusTimeoutSeconds} s; pipe connected: {Home.IsConnected}");
        }
    }

    private void OnConnected()
    {
        Dispatcher.UIThread.Post(() => SetAgentConnected(true));
    }

    private void OnDisconnected()
    {
        Dispatcher.UIThread.Post(() => SetAgentConnected(false));
    }

    internal void SetAgentConnected(bool connected)
    {
        if (connected)
        {
            Home.SetConnected();
            RefreshSettingsActivity();
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            General.ResetUpdateConnection();
        }

        Home.Reset();
        Probe.Reset();
        Config.Reset();
        Routing.Reset();
        Proxies.Reset();
        Sources.Reset();
        Diagnostics.Reset();
        HasConfigs = false;
    }

    private void OnVpnCatalogUpdated(string config)
    {
        Dispatcher.UIThread.Post(() => Config.RefreshVpnPriorities(config));
    }

    private void OnSnapshot(StatusSnapshot snapshot)
    {
        Dispatcher.UIThread.Post(() => Apply(snapshot));
    }

    internal void Apply(StatusSnapshot snapshot, bool updateGeneral = true)
    {
        MultiServer = snapshot.MultiServer;
        Config.Apply(snapshot);
        FleetSolo = ConfigFleet is not { } fleet || fleet.Standing.Count < 2;
        Routing.Apply(snapshot);
        Proxies.Apply(snapshot);
        Sources.Apply(snapshot);
        HasConfigs = Config.Configs.Count > 0;
        Config.NotifyHostFlagsChanged();
        // The connection card matches the agent's target against the freshly-reconciled config rows, so it
        // runs after Config.Apply.
        Home.Apply(snapshot);
        StopInitialStatusWait();
        if (InitialStatusTimedOut)
        {
            InitialStatusTimedOut = false;
            ClientLog.Info("Initial agent status recovered");
        }

        Connections.Apply(snapshot);
        if (updateGeneral)
        {
            General.Apply(snapshot);
        }

        Diagnostics.Apply(snapshot);
        Probe.Apply(snapshot);
        OfferConfigurationUpdates(snapshot.Configs);
    }
}
