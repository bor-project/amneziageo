using System.Collections.ObjectModel;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Controls;
using AmneziaGeo.Ui.Services;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Config screen: the shared configuration catalogue, the open-config manage editors (.conf / transport /
/// rename / delete), and the standalone "+ Новая конфигурация" import form. The shared-namespace name check
/// lives on the shell, reached through <c>_host</c>.
/// </summary>
internal partial class ConfigViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _host;
    private readonly IAgentConnection _connection;

    private IReadOnlyList<string> _configNames = [];
    private IReadOnlyList<string> _subscriptionNames = [];

    private static readonly TimeSpan StaleReread = TimeSpan.FromMinutes(5);
    private IReadOnlyList<(string Name, string? Revision)> _staleSubscriptions = [];
    private long _subscriptionsReadAt;
    private int _subscriptionsReadVersion;
    private int? _subscriptionStamp;
    private bool _subscriptionReadsEnabled = true;
    private IDisposable? _staleWatch;

    // The order a drag just sent; held until a snapshot arrives carrying it.
    private IReadOnlyList<string>? _pendingOrder;
    private string? _pendingOpenConfig;
    private string? _configBeforeCreate;
    private string _sectionConfigDefaultName = string.Empty;
    private string _sectionAddressName = string.Empty;
    private bool _sectionConfigSaving;

    // Whether the agent has reported its config catalogue, and whether entering the section waits for it.
    private bool _catalogueKnown;
    private bool _enterDeferred;

    // Текст другой программы, который ждёт каталога.
    private string? _outsideText;

    // Rename baseline: the open config's persisted name; a differing ConfigRename saves on the section Save.
    private string _baseConfigRename = string.Empty;

    // Narrow-window layout flag, pushed by the shell.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    [NotifyPropertyChangedFor(nameof(IsFieldRowNarrow))]
    private bool _isCompact;

    // Width of the pane the catalogue stands in, pushed by the view. The settings screen keeps the rail
    // beside the pane, so a window wide enough for two columns leaves the pane too narrow for them.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    [NotifyPropertyChangedFor(nameof(IsFieldRowNarrow))]
    private double _paneWidth;

    // Whether this section is the one currently shown, pushed by the shell; gates the footer Save bar so a
    // dirty edit does not bleed the bar over another section.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    private bool _isActiveSection;

    /// <summary>
    /// Идёт ли чтение подписки, которую заводит «Сохранить».
    /// </summary>
    [ObservableProperty]
    private bool _isLoadingSubscription;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsConfigManage))]
    [NotifyPropertyChangedFor(nameof(OpenPersonalProfile))]
    [NotifyPropertyChangedFor(nameof(ApplyCaption))]
    [NotifyPropertyChangedFor(nameof(IsSectionConfig))]
    [NotifyPropertyChangedFor(nameof(IsSectionExport))]
    [NotifyPropertyChangedFor(nameof(IsSectionSource))]
    [NotifyPropertyChangedFor(nameof(IsSectionRoutes))]
    [NotifyPropertyChangedFor(nameof(IsSectionTun))]
    [NotifyPropertyChangedFor(nameof(DeleteConfigPrompt))]
    [NotifyPropertyChangedFor(nameof(IsOpenConfigActive))]
    [NotifyPropertyChangedFor(nameof(UseOpenConfig))]
    [NotifyPropertyChangedFor(nameof(ShowConnectOpenConfig))]
    [NotifyPropertyChangedFor(nameof(CanExportOpenConfig))]
    [NotifyPropertyChangedFor(nameof(ShowNoConfigsHint))]
    [NotifyPropertyChangedFor(nameof(IsSectionCatalogue))]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    [NotifyPropertyChangedFor(nameof(OpenConfigSubscription))]
    [NotifyPropertyChangedFor(nameof(HasOpenConfigSubscription))]
    private string? _openConfig;

    [ObservableProperty]
    private ExportDialogViewModel? _configExport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSectionTun))]
    [NotifyPropertyChangedFor(nameof(ShowOpenXray))]
    [NotifyPropertyChangedFor(nameof(CanEditConfigText))]
    private ConfigTransportViewModel? _configTransport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(XrayDetailsCaption))]
    private bool _showXrayDetails;

    [ObservableProperty]
    private string _configDeleteStatus = string.Empty;

    [ObservableProperty]
    private bool _configDeletePending;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfigNameMissing))]
    private string _configRename = string.Empty;

    [ObservableProperty]
    private string _configRenameStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSectionImport))]
    [NotifyPropertyChangedFor(nameof(IsSectionConfig))]
    [NotifyPropertyChangedFor(nameof(IsSectionExport))]
    [NotifyPropertyChangedFor(nameof(IsSectionSource))]
    [NotifyPropertyChangedFor(nameof(IsSectionRoutes))]
    [NotifyPropertyChangedFor(nameof(IsSectionTun))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(ShowSaveButton))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(ShowNoConfigsHint))]
    [NotifyPropertyChangedFor(nameof(IsSectionCatalogue))]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    private bool _isCreatingSectionConfig;

    // Manage sub-section shown by the top menu (Config vs Export). Import is IsCreatingSectionConfig.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSectionConfig))]
    [NotifyPropertyChangedFor(nameof(IsSectionExport))]
    [NotifyPropertyChangedFor(nameof(IsSectionSource))]
    [NotifyPropertyChangedFor(nameof(IsSectionRoutes))]
    [NotifyPropertyChangedFor(nameof(IsSectionTun))]
    [NotifyPropertyChangedFor(nameof(SectionTitle))]
    [NotifyPropertyChangedFor(nameof(IsEditDirty))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private ConfigSection _manageSection = ConfigSection.Config;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveSectionConfig))]
    [NotifyPropertyChangedFor(nameof(SectionConfigNameMissing))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _sectionConfigName = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSaveSectionConfig))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyPropertyChangedFor(nameof(ShowXrayImportNotice))]
    [NotifyPropertyChangedFor(nameof(ShowSubscriptionImportHint))]
    private string _sectionConfigText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowXrayImportNotice))]
    [NotifyPropertyChangedFor(nameof(ShowSubscriptionImportHint))]
    [NotifyPropertyChangedFor(nameof(CanSaveSectionConfig))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _xraySubscriptionUnavailable;

    [ObservableProperty]
    private string _sectionConfigStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImportPicker))]
    [NotifyPropertyChangedFor(nameof(IsImportManual))]
    [NotifyPropertyChangedFor(nameof(IsImportCamera))]
    [NotifyPropertyChangedFor(nameof(ShowSectionTransport))]
    [NotifyPropertyChangedFor(nameof(ShowSaveButton))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    private ConfigImportMethod _importMethod = ConfigImportMethod.Picker;

    // Live QR scanner for the create form; non-null only while the camera method is active.
    [ObservableProperty]
    private ScanViewModel? _sectionScan;

    // Transport of the config being added: the same proxy / MTU / IPv6 the open config carries, committed
    // once the import gave the configuration a name.
    [ObservableProperty]
    private ConfigTransportViewModel? _sectionTransport;

    // Сколько самое меньшее крутится значок обновления подписки.
    private static readonly TimeSpan RefreshSpin = TimeSpan.FromSeconds(2);

    /// <summary>
    /// ctor
    /// </summary>
    public ConfigViewModel(MainWindowViewModel host, IAgentConnection connection)
    {
        _host = host;
        _connection = connection;
        Loc.Instance.CultureChanged += OnCultureChanged;
    }

    private void OnCultureChanged()
    {
        ServerRoutes?.RefreshWords();
        OnPropertyChanged(nameof(SectionTitle));
        OnPropertyChanged(nameof(XrayDetailsCaption));
        OnPropertyChanged(nameof(ApplyCaption));
        RefreshVpnPriorities(force: true);
        foreach (var row in Configs)
        {
            row.RefreshTransportProxyWords();
        }

        if (ConfigTransport is { } proxyTransport)
        {
            SeedProxyChoice(proxyTransport);
        }

        if (SectionTransport is { } draftTransport && DraftDetails is null)
        {
            draftTransport.ApplyProxyCatalog(_transportProxies, null, false);
        }

        foreach (var config in Configs)
        {
            config.RefreshLocalizedLabels();
        }

        foreach (var subscription in Subscriptions)
        {
            subscription.RefreshLocalizedLabels();
        }

        OnPropertyChanged(nameof(DeleteConfigPrompt));
    }

    /// <summary>
    /// Часы, по которым окно перечитывает список подписок.
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// Набор способов оболочки: шторка «Добавить» / «Экспорт».
    /// </summary>
    public ActionSheetViewModel Sheet => _host.Sheet;

    /// <summary>
    /// Карточка подключения оболочки: каталог берёт с неё замер серверов и подключение.
    /// </summary>
    public ConnectionViewModel Home => _host.Home;

    /// <summary>
    /// Configuration rows.
    /// </summary>
    public ObservableCollection<ConfigItemViewModel> Configs { get; } = [];

    /// <summary>
    /// Подписки, которыми ведётся часть каталога.
    /// </summary>
    public ObservableCollection<SubscriptionItemViewModel> Subscriptions { get; } = [];

    /// <summary>
    /// Есть ли хоть одна заведённая подписка.
    /// </summary>
    public bool HasSubscriptions => Subscriptions.Count > 0;

    /// <summary>
    /// Подписка, которой ведётся открытая конфигурация.
    /// </summary>
    public SubscriptionItemViewModel? OpenConfigSubscription
    {
        get
        {
            var row = Configs.FirstOrDefault(item => string.Equals(item.Name, OpenConfig, StringComparison.Ordinal));
            return row is { Subscription.Length: > 0 }
                ? Subscriptions.FirstOrDefault(item => string.Equals(item.Name, row.Subscription, StringComparison.Ordinal))
                : null;
        }
    }

    /// <summary>
    /// Ведётся ли открытая конфигурация подпиской.
    /// </summary>
    public bool HasOpenConfigSubscription => OpenConfigSubscription is not null;

    /// <summary>
    /// Идёт ли общее обновление подписок.
    /// </summary>
    [ObservableProperty]
    private bool _subscriptionsRefreshing;

    /// <summary>
    /// The same catalogue for the home picker, «не выбрано» first: the connection card takes no configuration
    /// at all, while the settings picker always shows one.
    /// </summary>
    public ObservableCollection<ConfigChoice> HomeConfigOptions { get; } = [ConfigChoice.None];

    /// <summary>
    /// The same catalogue for the probe picker, which offers real configurations alone: a probe is measured
    /// through a server, so «не выбрано» would name nothing to measure through.
    /// </summary>
    public ObservableCollection<ConfigChoice> ProbeConfigOptions { get; } = [];

    /// <summary>
    /// The names of the configurations currently known.
    /// </summary>
    public IReadOnlyList<string> ConfigNames => _configNames;

    public bool HasConfigs => Configs.Count > 0;

    public bool IsConfigManage => OpenConfig is not null;

    public bool IsSectionImport => IsCreatingSectionConfig;

    public bool IsSectionConfig => !IsCreatingSectionConfig && OpenConfig is not null && ManageSection == ConfigSection.Config;

    public bool IsSectionExport => !IsCreatingSectionConfig && OpenConfig is not null && ManageSection == ConfigSection.Export;
    public bool IsSectionSource => !IsCreatingSectionConfig && OpenConfig is not null && ManageSection == ConfigSection.Source;
    public bool IsSectionTun => !IsCreatingSectionConfig && ConfigTransport?.TunEditor is not null && ManageSection == ConfigSection.Tun;
    public bool ShowOpenXray => ConfigTransport is XrayTransportViewModel;
    public bool CanEditConfigText => ConfigTransport?.CanEditSource == true;
    public string XrayDetailsCaption => Loc.Instance.Get(ShowXrayDetails ? "Main_HideButton" : "Config_XrayDetails");
    public string SectionTitle => Loc.Instance.Get(SectionTitleKey);

    private string SectionTitleKey => ShowHistory
        ? (History?.HasUsage == true ? "Personal_DetailsTitle" : "Personal_HistoryTitle")
        : ManageSection switch
        {
            ConfigSection.Routes when IsSectionRoutes => "ServerRoutes_Title",
            ConfigSection.Source when IsSectionSource => "Main_ConfigTextLabel",
            ConfigSection.Tun when IsSectionTun => "Config_XrayTun",
            _ => "Main_ConfigSection",
        };

    /// <summary>
    /// Стоит ли на экране каталог карточек: нажатие по карточке открывает настройки конфигурации, «назад»
    /// возвращает сюда.
    /// </summary>
    public bool IsSectionCatalogue => !IsCreatingSectionConfig && OpenConfig is null && !ShowHistory && !ShowCatalogueLoader;

    /// <summary>
    /// Узка ли пана под карточки: меряется пана, а не окно вокруг неё.
    /// </summary>
    public bool IsNarrowPane => PaneWidth > 0 ? PaneWidth < UiLayout.CompactWidth : IsCompact;

    /// <summary>
    /// Узка ли пана под строку полей: по этой же мерке встают линии внутри блока прокси.
    /// </summary>
    public bool IsFieldRowNarrow => PaneWidth > 0 ? PaneWidth < UiLayout.FieldRowWidth : IsCompact;

    /// <summary>
    /// Сколько карточек стоит в строке каталога.
    /// </summary>
    public int CatalogColumns => IsNarrowPane ? 1 : 2;

    /// <summary>
    /// Стоят ли карточки одной колонкой во всю ширину.
    /// </summary>
    public bool ShowCardStack => IsSectionCatalogue && HasConfigs && PaneWidth > 0 && IsNarrowPane;

    /// <summary>
    /// Замощают ли карточки пану.
    /// </summary>
    public bool ShowCardGrid => IsSectionCatalogue && HasConfigs && PaneWidth > 0 && !IsNarrowPane;

    /// <summary>
    /// Есть ли что экспортировать.
    /// </summary>
    public bool CanExportOpenConfig => OpenConfig is not null;

    /// <summary>
    /// Пуст ли каталог: подсказка вместо карточек, пока конфигурации не добавлены.
    /// </summary>
    public bool ShowNoConfigsHint => IsSectionCatalogue && !HasConfigs && !Grouped;

    /// <summary>
    /// Delete-card prompt naming the open config.
    /// </summary>
    public string DeleteConfigPrompt => Loc.Instance.Get("Main_DeleteConfigPrompt", OpenConfig ?? string.Empty);

    public bool ConfigNameMissing => string.IsNullOrWhiteSpace(ConfigRename);

    public bool SectionConfigNameMissing => string.IsNullOrWhiteSpace(SectionConfigName);

    public bool SectionConfigNameIsDefault =>
        string.IsNullOrWhiteSpace(SectionConfigName)
        || string.Equals(SectionConfigName, _sectionConfigDefaultName, StringComparison.Ordinal);

    public bool CanSaveSectionConfig =>
        !ShowXrayImportNotice
        && (VpnLinkCodec.TryDecode(SectionConfigText) is not null || SubscriptionCodec.LooksLikeAddress(SectionConfigText))
        && !string.IsNullOrWhiteSpace(SectionConfigName);

    /// <summary>
    /// Черновик держит адрес подписки, а не конфигурацию: сохранение заведёт подписку.
    /// </summary>
    public bool SectionIsSubscription => SubscriptionCodec.LooksLikeAddress(SectionConfigText);

    /// <summary>
    /// Адрес подписки без шифрования: ключи приедут открытым текстом.
    /// </summary>
    public bool SectionSubscriptionInsecure => SubscriptionCodec.IsPlainAddress(SectionConfigText);

    /// <summary>
    /// Транспорт правится у конфигурации: адресу подписки применять его не к чему.
    /// </summary>
    public bool ShowSectionTransport => IsImportManual && !SectionIsSubscription && !ShowXrayImportNotice;

    private bool _supportsXray;

    public bool ShowXrayImportNotice => XraySubscriptionUnavailable
        || XrayLinkCodec.IsImportBlocked(SectionConfigText, _supportsXray);

    public bool ShowSubscriptionImportHint => SectionIsSubscription && !XraySubscriptionUnavailable;

    public bool IsImportPicker => ImportMethod == ConfigImportMethod.Picker;

    public bool IsImportManual => ImportMethod == ConfigImportMethod.Manual;

    public bool IsImportCamera => ImportMethod == ConfigImportMethod.Camera;

    /// <summary>
    /// Whether a live camera QR scanner is available on this platform.
    /// </summary>
    public bool CameraScanAvailable => QrCameraScannerHost.IsAvailable;

    // ---- Section Save/Cancel bar (#143): the open-config edits (name / .conf text / transport) are held and
    // committed atomically on the footer Save, reverted on Cancel; the same footer serves the import draft. ----

    // The open config's edits differ from their loaded baseline (name / .conf / transport).
    private bool RenameDirty => !string.Equals(ConfigRename ?? string.Empty, _baseConfigRename, StringComparison.Ordinal);

    /// <summary>
    /// Whether the open-config editors hold uncommitted changes. Not gated on the sub-section, so the footer
    /// stays up when switching Config ↔ Export with a pending edit (the editors are null during Import).
    /// </summary>
    public bool IsEditDirty =>
        (ConfigExport?.IsDirty ?? false) || (ConfigTransport?.IsDirty ?? false)
        || (ConfigTransport?.TunEditor?.IsDirty ?? false) || RenameDirty;

    private bool CurrentEditorDirty => ManageSection switch
    {
        ConfigSection.Routes => false,
        ConfigSection.Source => CanEditConfigText && ConfigExport?.IsDirty == true,
        ConfigSection.Tun => ConfigTransport?.TunEditor?.IsDirty == true,
        _ => IsEditDirty,
    };

    /// <summary>
    /// Whether the footer Save/Cancel bar is shown: an import draft, or dirty open-config edits (only while this
    /// section is the one on screen).
    /// </summary>
    public bool ShowSaveBar => IsActiveSection && (IsCreatingSectionConfig ? !IsImportPicker : CurrentEditorDirty);

    /// <summary>
    /// Есть ли черновик или правки, для которых раздел держит полосу «Сохранить».
    /// </summary>
    public bool HasUnsavedChanges => IsCreatingSectionConfig ? !IsImportPicker : IsEditDirty;

    /// <summary>
    /// Имя несохранённого: черновика или открытой конфигурации.
    /// </summary>
    public string UnsavedName => IsCreatingSectionConfig ? SectionConfigName : OpenConfig ?? string.Empty;

    /// <summary>
    /// Whether the footer Save button is shown: the import draft shows it once in manual entry; edits always.
    /// </summary>
    public bool ShowSaveButton => !IsCreatingSectionConfig || IsImportManual;

    /// <summary>
    /// Whether the footer Save button is enabled.
    /// </summary>
    public bool CanSave => IsCreatingSectionConfig ? CanSaveSectionConfig : CurrentEditorDirty;

    /// <summary>
    /// Whether Save carries a websocket address the front did not accept: it still saves, dimmed to say what is
    /// being saved has not answered.
    /// </summary>
    public bool SaveUnverified => (ConfigTransport?.ProbeFailed ?? false) || (SectionTransport?.ProbeFailed ?? false);

    private void RefreshEditBar()
    {
        OnPropertyChanged(nameof(CanApplyOpenConfigurationUpdate));
        OnPropertyChanged(nameof(IsEditDirty));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(ShowSaveButton));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(SaveUnverified));
    }

    private void OnEditScopeDirty(object? sender, EventArgs e) => RefreshEditBar();

    // Landing on the Config section with nothing open: open the active config, or the first one, so it
    // never opens empty. A create-form draft in progress is left alone.
    public void SelectFirstIfNone()
    {
        if (OpenConfig is not null || IsCreatingSectionConfig || Configs.Count == 0)
        {
            return;
        }

        OpenConfig = PreferredDefaultConfig();
    }

    // The active config when it is one of ours, else the first in the catalogue.
    private string PreferredDefaultConfig()
    {
        var active = _host.Home.ActiveConfig;
        if (active is not null && Configs.Any(c => string.Equals(c.Name, active.Name, StringComparison.Ordinal)))
        {
            return active.Name;
        }

        return Configs[0].Name;
    }

    // Re-raise the host-derived flags after the shell recomputes them on a snapshot.
    public void NotifyHostFlagsChanged()
    {
        NotifyActiveConfigChanged();
    }

    // Re-read the active switch after the connection card's active config changes.
    public void NotifyActiveConfigChanged()
    {
        OnPropertyChanged(nameof(IsOpenConfigActive));
        OnPropertyChanged(nameof(UseOpenConfig));
        OnPropertyChanged(nameof(ShowConnectOpenConfig));
        OnPropertyChanged(nameof(CanSelectOpenConfig));
    }

    /// <summary>
    /// Whether the open config is the one the next connect binds to.
    /// </summary>
    public bool IsOpenConfigActive =>
        OpenConfig is { Length: > 0 } && string.Equals(OpenConfig, _host.Home.ActiveConfig?.Name, StringComparison.Ordinal);

    /// <summary>
    /// Используется ли открытая конфигурация. Тумблер ставит её целью или снимает выбор.
    /// </summary>
    public bool UseOpenConfig
    {
        get => OpenConfigUsed;
        set
        {
            if (value == OpenConfigUsed)
            {
                return;
            }

            _ = UseOpenConfigAsync(value);
        }
    }

    /// <summary>
    /// Используется ли открытая конфигурация: у машины с одним туннелем это цель подключения.
    /// </summary>
    protected virtual bool OpenConfigUsed => IsOpenConfigActive;

    /// <summary>
    /// Отправляет выбор и перечитывает тумблер из состояния, которое вышло.
    /// </summary>
    protected virtual async Task UseOpenConfigAsync(bool used)
    {
        if (!used)
        {
            await _host.Home.ClearActiveConfigAsync();
        }
        else if (Configs.FirstOrDefault(row => string.Equals(row.Name, OpenConfig, StringComparison.Ordinal)) is { } target)
        {
            await _host.Home.UseConfigAsync(target);
        }

        OnPropertyChanged(nameof(UseOpenConfig));
    }

    /// <summary>
    /// Whether the open config offers to be dialled: the agent is there and no tunnel runs yet. Dialling is how
    /// a config becomes the target, so the offer stands on every config, not only the one already picked.
    /// </summary>
    public bool ShowConnectOpenConfig =>
        OpenConfig is { Length: > 0 } && OpenProfile.CanConnect && _host.Home.IsConnected && !_host.Home.IsTunnelActive;

    /// <summary>
    /// Поднимает туннель на открытой конфигурации.
    /// </summary>
    [RelayCommand]
    private async Task ConnectOpenConfig()
    {
        if (!ShowConnectOpenConfig || OpenConfig is not { Length: > 0 } name)
        {
            return;
        }

        await _host.Home.ToggleConfigConnectionAsync(name, true);
    }

    [RelayCommand]
    private async Task OpenConfigSourceAsync()
    {
        ManageSection = ConfigSection.Source;
        if (ConfigExport is { } export)
        {
            await export.LoadAsync();
        }
    }

    [RelayCommand]
    private void OpenTunEditor()
    {
        if (ConfigTransport?.TunEditor is not null)
        {
            ManageSection = ConfigSection.Tun;
        }
    }

    [RelayCommand]
    private void ToggleXrayDetails() => ShowXrayDetails = !ShowXrayDetails;

    [RelayCommand]
    private void OpenTrafficFilters() => _host.ShowRouting();

    // Entering the config settings section: keep an in-progress draft, otherwise stand on the catalogue, where a
    // card opens the settings of its own configuration.
    public void EnterSection()
    {
        History = null;
        ShowXrayDetails = false;
        ManageSection = ConfigSection.Config;
        if (IsCreatingSectionConfig)
        {
            return;
        }

        // The agent has not reported its configs yet: hold the section on a loader. Opening the import draft
        // here would stick, since a later catalogue never pulls the section back out of it (#137).
        if (Configs.Count == 0 && !_catalogueKnown)
        {
            _enterDeferred = true;
            NotifyCatalogueChanged();
            return;
        }

        OpenConfig = null;
    }

    // Top menu: Config / Import / Export. Import begins a fresh create draft; Config / Export land on the open
    // config (or the active / first when none is open) and pick the sub-section.
    [RelayCommand]
    private void SelectConfigSection(string target)
    {
        if (target == "import")
        {
            BeginManualImport();
            return;
        }

        ShowXrayDetails = false;
        LeaveImport();
        SelectFirstIfNone();
        ManageSection = target == "export" ? ConfigSection.Export : ConfigSection.Config;
        if (ManageSection == ConfigSection.Export && ConfigExport is { } export)
        {
            _ = export.LoadExportAsync();
        }
    }

    /// <summary>
    /// Возвращает с экрана экспорта и из черновика импорта туда, откуда их открыли. Отдаёт, сделан ли шаг.
    /// </summary>
    public bool TryNavigateBack()
    {
        if (ShowHistory)
        {
            History = null;
            return true;
        }

        if (IsSectionExport || IsSectionSource || IsSectionTun || IsSectionRoutes)
        {
            SelectConfigSection("config");
            return true;
        }

        if (!IsCreatingSectionConfig)
        {
            // Настройки конфигурации возвращают в каталог, из которого их открыли.
            if (OpenConfig is null)
            {
                return false;
            }

            OpenConfig = null;
            return true;
        }

        AbandonCreate();
        return true;
    }

    /// <summary>
    /// Переводит секцию конфигураций в импорт.
    /// </summary>
    public void EnterImportSection()
    {
        if (!IsCreatingSectionConfig)
        {
            BeginSectionConfig();
        }
    }

    /// <summary>
    /// Открывает настройки конфигурации, карточку которой нажали.
    /// </summary>
    [RelayCommand]
    private void OpenCard(ConfigItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        OpenConfigFor(item.Name);
    }

    /// <summary>
    /// Отмечает в каталоге карточку, по которой кликнули или в которую вошли пультом. Пока туннеля нет,
    /// отмеченная становится целью; при живом туннеле рамка только ходит, а цель меняет переподключение.
    /// </summary>
    [RelayCommand]
    private void PickCard(ConfigItemViewModel? item)
    {
        foreach (var row in Configs)
        {
            row.IsPicked = ReferenceEquals(row, item);
        }

        if (item is not null && !_host.Home.IsTunnelActive)
        {
            _host.Home.ActiveConfig = item;
        }
    }

    /// <summary>
    /// Двигает отмеченную карточку на шаг по каталогу и записывает порядок. Возвращает новое место
    /// или -1.
    /// </summary>
    public int MovePicked(int delta)
    {
        if (!IsSectionCatalogue || Configs.FirstOrDefault(row => row.IsPicked) is not { } picked)
        {
            return -1;
        }

        var cards = CardsFor(picked);
        var from = cards.IndexOf(picked);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= cards.Count)
        {
            return -1;
        }

        cards.Move(from, to);
        if (ApplyOrderCommand.CanExecute(null))
        {
            ApplyOrderCommand.Execute(null);
        }

        return to;
    }

    /// <summary>
    /// Ведёт рамку каталога за целью: подключение, добавление и удаление ставят её сами, и рамка идёт следом.
    /// </summary>
    public void FollowActiveCard(string? name)
    {
        if (name is not { Length: > 0 })
        {
            return;
        }

        foreach (var row in Configs)
        {
            row.IsPicked = string.Equals(row.Name, name, StringComparison.Ordinal);
        }
    }

    // Ставит рамку на используемую конфигурацию, пока в каталоге ничего не выбрано.
    private void EnsurePickedCard()
    {
        if (Configs.Any(row => row.IsPicked))
        {
            return;
        }

        if (Configs.FirstOrDefault(row => row.IsSelected) is { } active)
        {
            PickCard(active);
        }
    }

    /// <summary>
    /// Открывает настройки названной конфигурации, минуя выбор в каталоге.
    /// </summary>
    public void OpenConfigFor(string name)
    {
        if (IsCreatingSectionConfig)
        {
            CancelSectionConfig();
        }

        ManageSection = ConfigSection.Config;
        OpenConfig = name;
    }

    // Discard an in-progress draft before switching to Config / Export.
    private void LeaveImport()
    {
        if (IsCreatingSectionConfig)
        {
            AbandonCreate();
        }
    }

    /// <summary>
    /// Разбирает снимок. Машине с одним туннелем в нём нужны только конфигурации.
    /// </summary>
    private IReadOnlyList<TransportProxySummary> _transportProxies = [];

    public ProfilePresentation OpenProfile => OpenConfig is { } name && _transportEntries.TryGetValue(name, out var entry)
        ? ProfilePresentation.Select(entry.IsXray, _supportsXray)
        : ProfilePresentation.Select(false);

    [ObservableProperty]
    private XrayDetails? _draftDetails;

    private IReadOnlyDictionary<string, ConfigEntry> _transportEntries = new Dictionary<string, ConfigEntry>();

    public bool CanSelectOpenConfig => OpenProfile.CanConnect || (!_multiServer && !_host.Home.IsTunnelActive);

    public virtual void Apply(StatusSnapshot snapshot)
    {
        _multiServer = snapshot.MultiServer;
        _transportProxies = snapshot.TransportProxies ?? _transportProxies;
        var previousProfile = OpenProfile;
        var capabilityChanged = _supportsXray != snapshot.SupportsXray;
        _supportsXray = snapshot.SupportsXray;
        var changed = _subscriptionStamp != snapshot.SubscriptionStamp;
        _subscriptionStamp = snapshot.SubscriptionStamp;
        ApplyEntries(snapshot.Configs, previousProfile);
        if (changed && _subscriptionStamp is not null)
        {
            _staleSubscriptions = [];
            StopStaleRead();
            _ = LoadSubscriptionsAsync();
        }
        if (capabilityChanged)
        {
            OnPropertyChanged(nameof(ShowXrayImportNotice));
            OnPropertyChanged(nameof(ShowSubscriptionImportHint));
            OnPropertyChanged(nameof(CanSaveSectionConfig));
            SaveSectionCommand.NotifyCanExecuteChanged();
        }
        if (DraftDetails is null)
        {
            SectionTransport?.ApplyProxyCatalog(_transportProxies, null, false);
        }
    }

    // Строка каталога. Режим ставит свою.
    protected virtual ConfigItemViewModel NewRow(string name)
    {
        return new ConfigItemViewModel { Name = name };
    }

    /// <summary>
    /// Reconciles the config catalogue from the snapshot.
    /// </summary>
    public void Apply(IReadOnlyList<ConfigEntry> entries)
    {
        var previousProfile = OpenProfile;
        ApplyEntries(entries, previousProfile);
    }

    private void ApplyEntries(IReadOnlyList<ConfigEntry> entries, ProfilePresentation previousProfile)
    {
        _transportEntries = entries.ToDictionary(one => one.Name, StringComparer.Ordinal);
        UpdateServerRoutes();
        if (previousProfile != OpenProfile)
        {
            OnPropertyChanged(nameof(OpenProfile));
            OnPropertyChanged(nameof(CanSelectOpenConfig));
            OnPropertyChanged(nameof(ShowConnectOpenConfig));
        }
        // Reconcile in place (match by name) rather than Clear()+Add(): rebuilding the collection on
        // every snapshot push would regenerate every row's controls, flickering the list each tick even
        // though usually only the status field moves during a connect. Update the existing rows instead.
        // A drag just sent its order: leave the rows where the user put them until the agent's snapshot
        // carries that order back, so a snapshot already on its way does not throw them about meanwhile.
        var holdOrder = _pendingOrder is { } pending
            && !pending.SequenceEqual(entries.Select(e => e.Name), StringComparer.Ordinal);
        if (!holdOrder)
        {
            _pendingOrder = null;
        }

        var present = entries.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        holdOrder |= ListReorder<ConfigItemViewModel>.IsPreviewing(Configs)
            && present.Count == Configs.Count && Configs.All(row => present.Contains(row.Name));
        for (var i = Configs.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Configs[i].Name))
            {
                Configs.RemoveAt(i);
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var existing = Configs.FirstOrDefault(c => string.Equals(c.Name, entry.Name, StringComparison.Ordinal));
            if (existing is null)
            {
                existing = NewRow(entry.Name);
                existing.SaveTransport = SaveTransportAsync;
                existing.SaveProxy = SaveProxyAsync;
                Configs.Insert(Math.Min(i, Configs.Count), existing);
            }
            else
            {
                var from = Configs.IndexOf(existing);
                if (from != i && !holdOrder)
                {
                    Configs.Move(from, i);
                }
            }

            // Состояние подключения ставит ConnectionViewModel: круг карточки идёт за кнопкой в шапке.
            existing.SupportsXray = _supportsXray;
            existing.IsXray = entry.IsXray;
            existing.Endpoint = entry.Endpoint;
            existing.GeoSplit = entry.GeoSplit;
            existing.Rules = entry.Rules;
            existing.UseWebSocket = entry.WebSocket;
            existing.Dns = entry.Dns;
            existing.Exclusions = entry.Exclusions;
            existing.Mtu = entry.Mtu;
            existing.ConfigMtu = entry.ConfigMtu;
            existing.MtuMode = entry.MtuMode;
            existing.ResolvedMtu = entry.ResolvedMtu;
            existing.UseIpv6 = entry.UseIpv6;
            existing.Ipv6Mode = entry.Ipv6Mode;
            existing.Ipv6Available = entry.Ipv6Available;
            existing.UseRouter = entry.UseRouter;
            existing.UseRouting = entry.UseRouting;
            existing.AllowInbound = entry.AllowInbound;
            existing.InboundNetwork = entry.InboundNetwork;
            existing.AllowSignal = entry.AllowSignal;
            existing.SignalOffered = entry.SignalOffered;
            existing.ServerListsOnly = entry.ServerListsOnly;
            existing.ServerOurs = entry.ServerOurs;
            existing.HoldTraffic = entry.HoldTraffic;
            existing.VpnDnsMode = entry.VpnDnsMode;
            existing.VpnDns = entry.VpnDns;
            existing.VpnDnsShown = entry.VpnDnsShown;
            existing.VpnDnsNetwork = entry.VpnDnsNetwork;
            existing.ServerDns = entry.ServerDns;
            existing.DefaultDns = entry.DefaultDns;
            existing.DefaultDnsNetwork = entry.DefaultDnsNetwork;
            existing.Address = entry.Address;
            existing.WebSocketFront = entry.WebSocketFront;
            existing.WebSocketHost = entry.WebSocketHost;
            existing.WebSocketPort = entry.WebSocketPort;
            existing.WebSocketManual = entry.WebSocketManual;
            existing.HandshakeAgeSeconds = entry.HandshakeAgeSeconds;
            existing.RxBitsPerSecond = entry.RxBitsPerSecond;
            existing.TxBitsPerSecond = entry.TxBitsPerSecond;
            existing.HandshakesPerMinute = entry.HandshakesPerMinute;
            existing.LinkChurning = entry.LinkChurning;
            existing.LinkLossPercent = entry.LossPercent;
            existing.LinkLossStreak = entry.LossStreak;
            existing.LinkRttMs = entry.RttMs;
            existing.Subscription = entry.Subscription;
            existing.SubscriptionGone = entry.SubscriptionGone;
            existing.SubscriptionStale = entry.SubscriptionStale;
            existing.SubscriptionFault = entry.SubscriptionFault;
            existing.SubscriptionFaultDetail = entry.SubscriptionDetail;
            existing.ApplyTransportProxy(entry, _transportProxies);
        }

        _configNames = [.. entries.Select(e => e.Name)];

        if (_subscriptionStamp is null)
        {
            UpdateSubscriptionReads(entries);
        }

        RefreshOpenTransportFront();
        RefreshVpnPriorities();
        ReconcileConfigOptions();
        EnsurePickedCard();

        // A config just imported in the Config section: open it once its row arrives so OnOpenConfigChanged
        // seeds the transport editor from the real snapshot row instead of all-defaults.
        ResolvePendingOpenConfig();

        // The open config is gone (deleted from the server list or elsewhere): fall back to the catalogue, so the
        // editors never key by a name the agent no longer has.
        if (OpenConfig is { } open && _pendingOpenConfig is null && !_configNames.Contains(open, StringComparer.Ordinal))
        {
            OpenConfig = null;
        }

        DescribeConfigurationUpdates(entries);
        SyncPersonalCatalogue();
        NotifyHasConfigsChanged();
        NotifyOpenConfigSubscriptionChanged();
        MarkCatalogueKnown();
    }

    /// <summary>
    /// Tears down all config state on disconnect: the backing rows are about to be cleared, so a stale editor
    /// would keep firing IPC at a dead pipe until the next reconnect snapshot rebuilds the list.
    /// </summary>
    public void Reset()
    {
        _catalogueKnown = false;
        _enterDeferred = false;
        NotifyCatalogueChanged();
        Configs.Clear();
        Subscriptions.Clear();
        History = null;
        Groups.Clear();
        Grouped = false;
        OnPropertyChanged(nameof(HasSubscriptions));
        OpenConfig = null;
        _pendingOpenConfig = null;
        _configNames = [];
        _subscriptionNames = [];
        _subscriptionStamp = null;
        _staleSubscriptions = [];
        _subscriptionsReadVersion++;
        StopStaleRead();
        IsCreatingSectionConfig = false;
        ImportMethod = ConfigImportMethod.Picker;
        SectionScan = null;
        ManageSection = ConfigSection.Config;
        ReconcileConfigOptions();
        NotifyHasConfigsChanged();
    }

    // Opens the config an import pinned, as soon as the catalogue holds it. Called after the import too: the
    // snapshot carrying the new row can land while the import is still in flight, and waiting for the next push
    // would leave the section on an empty picker.
    private void ResolvePendingOpenConfig()
    {
        if (_pendingOpenConfig is not { } pending || !_configNames.Contains(pending, StringComparer.Ordinal))
        {
            return;
        }

        _pendingOpenConfig = null;
        OpenConfig = pending;
    }

    /// <summary>
    /// Whether the section waits for a catalogue the agent has not reported yet.
    /// </summary>
    public bool ShowCatalogueLoader => _enterDeferred;

    // The first snapshot settles the catalogue: an empty one now means there are no configs, and a section held
    // on its loader can finally land somewhere.
    private void MarkCatalogueKnown()
    {
        if (_catalogueKnown)
        {
            return;
        }

        _catalogueKnown = true;
        TakeOutsideText();
        if (!_enterDeferred)
        {
            return;
        }

        _enterDeferred = false;
        NotifyCatalogueChanged();
        if (IsActiveSection)
        {
            EnterSection();
        }
    }

    // Кладёт в черновик текст другой программы, пока раздел на экране.
    private void TakeOutsideText()
    {
        if (_outsideText is not { } text)
        {
            return;
        }

        _outsideText = null;
        if (IsActiveSection && _host.IsSettings)
        {
            ImportFromOutside(text);
        }
    }

    private void NotifyHasConfigsChanged()
    {
        OnPropertyChanged(nameof(HasConfigs));
        NotifyCatalogueChanged();
    }

    // Каталог сменил вид: загрузчик, карточки и подсказка пустого каталога ходят вместе.
    private void NotifyCatalogueChanged()
    {
        OnPropertyChanged(nameof(ShowCatalogueLoader));
        OnPropertyChanged(nameof(IsSectionCatalogue));
        OnPropertyChanged(nameof(ShowCardStack));
        OnPropertyChanged(nameof(ShowCardGrid));
        OnPropertyChanged(nameof(ShowNoConfigsHint));
    }

    // Раздел открыли: рамка встаёт на используемую конфигурацию, куда бы её ни увели в прошлый раз.
    partial void OnIsActiveSectionChanged(bool value)
    {
        if (value)
        {
            FollowActiveCard(_host.Home.ActiveConfig?.Name);
            _ = LoadSubscriptionsAsync();
        }
    }

    /// <summary>
    /// Перечитывает список подписок у агента и сводит с ним строки каталога.
    /// </summary>
    public Task LoadSubscriptionsAsync() => ReadSubscriptionsAsync([]);

    private async Task ReadSubscriptionsAsync(IReadOnlyList<string> arguments)
    {
        if (!_subscriptionReadsEnabled)
        {
            return;
        }

        var version = ++_subscriptionsReadVersion;
        _subscriptionsReadAt = Clock.GetTimestamp();
        ScheduleStaleRead();
        var command = new IpcCommand(IpcContract.OpListSubscriptions, arguments);
        var ack = await Ask(command);
        if (version != _subscriptionsReadVersion || ack is not { Ok: true })
        {
            return;
        }

        var entries = ParseSubscriptions(ack.Message);
        if (entries is null)
        {
            return;
        }

        var previous = OpenConfigSubscription?.Personal;
        var present = entries.Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
        for (var i = Subscriptions.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(Subscriptions[i].Name))
            {
                Subscriptions.RemoveAt(i);
            }
        }

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var existing = Subscriptions.FirstOrDefault(item => string.Equals(item.Name, entry.Name, StringComparison.Ordinal));
            if (existing is null)
            {
                existing = new SubscriptionItemViewModel(RefreshSubscriptionAsync) { Name = entry.Name };
                Subscriptions.Insert(Math.Min(i, Subscriptions.Count), existing);
            }

            existing.Title = entry.Title;
            existing.CheckedAt = entry.CheckedAt;
            existing.LastError = entry.LastError;
            existing.Offered = entry.Offered;
            existing.Fault = entry.Fault;
            existing.FaultDetail = entry.FaultDetail;
            var hadUsage = existing.HasUsage;
            existing.ApplyPersonal(entry, RunProfileAsync);
            if (History == existing && existing.HasUsage != hadUsage)
            {
                OnPropertyChanged(nameof(SectionTitle));
            }
        }

        _subscriptionNames = [.. entries.Select(entry => entry.Name)];
        SyncPersonalCatalogue();
        OnPropertyChanged(nameof(HasSubscriptions));
        NotifyOpenConfigSubscriptionChanged();
        _host.Home.NotifyConfigUpdate();
        var next = OpenConfigSubscription?.Personal;
        if (previous is not null && next is not null && !HasUnsavedChanges
            && ConfigExport is { IsReady: true, IsDirty: false } export
            && (previous.AppliedVersion != next.AppliedVersion || !previous.Profiles.SequenceEqual(next.Profiles)))
        {
            await export.LoadAsync();
        }
    }

    /// <summary>
    /// Ревизия, которую сервер подписки назвал последней; пусто, пока список подписок её не назвал.
    /// </summary>
    public string OfferedRevision(string subscription)
    {
        return Subscriptions.FirstOrDefault(item => string.Equals(item.Name, subscription, StringComparison.Ordinal))?.Offered
            ?? string.Empty;
    }

    private void UpdateSubscriptionReads(IReadOnlyList<ConfigEntry> entries)
    {
        var stale = entries
            .Where(entry => entry.SubscriptionStale && entry.Subscription.Length > 0)
            .Select(entry => (entry.Subscription, entry.SubscriptionOfferedRevision))
            .Distinct()
            .OrderBy(item => item.Subscription, StringComparer.Ordinal)
            .ThenBy(item => item.SubscriptionOfferedRevision, StringComparer.Ordinal)
            .ToArray();
        var staleChanged = !_staleSubscriptions.SequenceEqual(stale);
        _staleSubscriptions = stale;

        if (stale.Length == 0)
        {
            StopStaleRead();
        }

        var unknown = entries.Any(entry => !entry.SubscriptionStale && entry.Subscription.Length > 0
            && !_subscriptionNames.Contains(entry.Subscription, StringComparer.Ordinal));
        if (unknown || (staleChanged && stale.Length > 0))
        {
            _ = LoadSubscriptionsAsync();
        }
    }

    /// <summary>
    /// Приостанавливает чтение подписок при закрытии окна или уходе из сеанса.
    /// </summary>
    internal void SetSubscriptionReadsEnabled(bool enabled)
    {
        if (_subscriptionReadsEnabled == enabled)
        {
            return;
        }

        _subscriptionReadsEnabled = enabled;
        if (!enabled)
        {
            _subscriptionsReadVersion++;
            StopStaleRead();
        }
        else if (IsActiveSection || _subscriptionStamp is not null || Configs.Any(row => row.Subscription.Length > 0))
        {
            _ = LoadSubscriptionsAsync();
        }
    }

    /// <summary>
    /// Перечитывает ожидающие подписки по истечении срока.
    /// </summary>
    internal Task RereadStaleAsync()
    {
        if (!_subscriptionReadsEnabled || _staleSubscriptions.Count == 0)
        {
            return Task.CompletedTask;
        }

        if (RemainingStaleDelay() > TimeSpan.Zero)
        {
            if (_staleWatch is null)
            {
                ScheduleStaleRead();
            }
            return Task.CompletedTask;
        }

        return LoadSubscriptionsAsync();
    }

    private TimeSpan RemainingStaleDelay()
    {
        var elapsed = Clock.GetElapsedTime(_subscriptionsReadAt);
        return StaleReread - elapsed;
    }

    private void ScheduleStaleRead()
    {
        StopStaleRead();
        if (_staleSubscriptions.Count == 0)
        {
            return;
        }

        var remaining = RemainingStaleDelay();
        var milliseconds = Math.Ceiling(remaining.TotalMilliseconds);
        var wait = Math.Max(1, milliseconds);
        var delay = TimeSpan.FromMilliseconds(wait);
        _staleWatch = DispatcherTimer.RunOnce(OnStaleReadDue, delay, DispatcherPriority.Background);
    }

    private void OnStaleReadDue()
    {
        _staleWatch = null;
        _ = RereadStaleAsync();
    }

    private void StopStaleRead()
    {
        _staleWatch?.Dispose();
        _staleWatch = null;
    }

    // Кнопка у заголовка настроек читает и каталог, и список подписок.
    private void NotifyOpenConfigSubscriptionChanged()
    {
        OnPropertyChanged(nameof(OpenConfigSubscription));
        OnPropertyChanged(nameof(HasOpenConfigSubscription));
    }

    private static IReadOnlyList<SubscriptionEntry>? ParseSubscriptions(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<SubscriptionEntry>>(json, IpcJson.Options);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Перечитывает все подписки разом, не дожидаясь их срока.
    /// </summary>
    [RelayCommand]
    private async Task RefreshAllSubscriptions()
    {
        if (SubscriptionsRefreshing || Subscriptions.Any(row => row.Busy))
        {
            return;
        }

        SubscriptionsRefreshing = true;
        try
        {
            await Ask(new IpcCommand(IpcContract.OpRefreshSubscription, []));
            RefreshVpnPriorities(force: true);
            await LoadSubscriptionsAsync();
        }
        finally
        {
            SubscriptionsRefreshing = false;
        }
    }

    /// <summary>
    /// Перечитывает подписку, которой пришла конфигурация карточки.
    /// </summary>
    // Кнопка не гаснет на время чтения: погасшую пульт роняет из фокуса. Повторный запуск отсекает SubscriptionRefreshing.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshConfigSubscription(ConfigItemViewModel? row)
    {
        if (row is not { Subscription.Length: > 0 })
        {
            return;
        }

        var item = Subscriptions.FirstOrDefault(sub => string.Equals(sub.Name, row.Subscription, StringComparison.Ordinal));
        if (item is null || row.SubscriptionRefreshing)
        {
            return;
        }

        row.SubscriptionRefreshing = true;
        try
        {
            await Task.WhenAll(RefreshSubscriptionAsync(item), Task.Delay(RefreshSpin));
        }
        finally
        {
            row.SubscriptionRefreshing = false;
        }
    }

    // Перечитывает одну подписку по кнопке строки, держа значок не меньше двух секунд.
    private async Task RefreshSubscriptionAsync(SubscriptionItemViewModel item)
    {
        if (item.Busy || SubscriptionsRefreshing)
        {
            return;
        }

        item.Busy = true;
        try
        {
            item.ActionError = string.Empty;
            var command = new IpcCommand(IpcContract.OpRefreshSubscription, [item.Name]);
            var asked = Ask(command);
            var delay = Task.Delay(RefreshSpin);
            await Task.WhenAll(asked, delay);
            var ack = await asked;
            if (!item.IsPersonal)
            {
                item.LastError = ack is { Ok: false } ? ack.Message : string.Empty;
            }
            else if (ack is null)
            {
                item.ActionError = Loc.Instance.Get("Personal_Interrupted");
            }
            if (OpenConfigSubscription?.Name == item.Name)
            {
                RefreshVpnPriorities(force: !HasUnsavedChanges);
                if (ack is { Ok: true } && !HasUnsavedChanges && !item.IsPersonal && ConfigExport is { CanExportConf: false, IsDirty: false } export)
                {
                    await export.LoadAsync();
                }
            }
            await LoadSubscriptionsAsync();
            if (ack is { Ok: false } && item.IsPersonal && string.IsNullOrEmpty(item.LastError))
            {
                item.ActionError = Loc.Instance.Get("Personal_Failed");
            }
        }
        finally
        {
            item.Busy = false;
        }
    }

    private async Task<bool> SaveProxyAsync(ConfigItemViewModel item, bool enabled)
    {
        var usage = enabled ? "on" : "off";
        var usesPlan = item.HasProxyPlan;
        var command = usesPlan
            ? new IpcCommand(IpcContract.OpProxyFailover, [item.Name, usage])
            : new IpcCommand(IpcContract.OpSelectTransportProxy,
                [item.Name, System.Text.Json.JsonSerializer.Serialize(item.SelectedProxyReference, IpcJson.Options), usage]);
        var ack = await Ask(command);
        if (ack?.Ok != true)
        {
            return false;
        }

        if (usesPlan)
        {
            if (TransportProxyWords.Read<ProxyFailoverPlan>(ack) is not { } plan)
            {
                return false;
            }

            item.ApplyProxyUsage(plan);
        }

        await _host.Home.ReconnectLiveAsync(item);
        return true;
    }

    private async Task<bool> SaveTransportAsync(ConfigItemViewModel item)
    {
        var mtu = item.MtuMode == MtuMode.Custom && item.Mtu is >= MtuModes.MinMtu and <= MtuModes.MaxMtu
            ? item.Mtu.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;

        var ack = await Ask(new IpcCommand(IpcContract.OpSetWebSocket,
        [
            item.Name,
            item.UseWebSocket ? "on" : "off",
            mtu,
            Ipv6Modes.Text(item.Ipv6Mode ?? (item.UseIpv6 ? Ipv6Mode.On : Ipv6Mode.Off)),
            MtuModes.Text(item.MtuMode),
            item.UseRouter ? "on" : "off",
            item.AllowInbound ? "on" : "off",
            item.InboundNetwork ? "on" : "off",
            item.UseRouting ? "on" : "off",
        ]));
        if (ack is not { Ok: true })
        {
            return false;
        }

        await _host.Home.ReconnectLiveAsync(item);
        return true;
    }

    // Команда агенту; оборванная труба - не повод ронять экран, ответа просто нет.
    private async Task<IpcAck?> Ask(IpcCommand command, bool raw = false)
    {
        try
        {
            return raw
                ? await _connection.SendCommandRawAsync(command).ConfigureAwait(false)
                : await _connection.SendCommandAsync(command).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    partial void OnOpenConfigChanged(string? value)
    {
        LeaveServerRoutes();
        History = null;
        OnPropertyChanged(nameof(OpenProfile));
        OnPropertyChanged(nameof(CanSelectOpenConfig));
        RefreshVpnPriorities();
        NotifyConfigurationUpdate();
        ConfigurationUpdateError = string.Empty;
        ConfigCacheResetStatus = string.Empty;
        // Возврат из настроек в каталог - то же открытие списка.
        if (value is null)
        {
            FollowActiveCard(_host.Home.ActiveConfig?.Name);
        }

        ShowXrayDetails = false;
        ConfigDeleteStatus = string.Empty;
        ConfigDeletePending = false;
        // Set the rename baseline before the field so seeding it does not read as a dirty edit (#143).
        _baseConfigRename = value ?? string.Empty;
        ConfigRename = value ?? string.Empty;
        ConfigRenameStatus = string.Empty;
        if (value is null)
        {
            ConfigExport = null;
            ConfigTransport = null;
            RefreshEditBar();
            return;
        }

        var export = new ExportDialogViewModel(_connection, value);
        ConfigExport = export;
        _ = export.LoadAsync();

        var item = Configs.FirstOrDefault(c => string.Equals(c.Name, value, StringComparison.Ordinal));
        ConfigTransportViewModel profile = item is { IsXray: true }
            ? new XrayTransportViewModel(_connection, value, item)
            : new AmneziaWgTransportViewModel(_connection, value, item);
        profile.ShowServerRoutes = OpenServerRoutesCommand;
        ConfigTransport = profile;
        ConfigTransport.ServerListsOnly = item?.ServerListsOnly ?? false;
        ConfigTransport.ServerOurs = item?.ServerOurs ?? false;
        SeedProxyChoice(ConfigTransport);
        if (OpenProfile.SupportsTransportProxy)
        {
            ConfigTransport.StartSelectedProxyChecks();
        }
        RefreshEditBar();
    }

    // Переносит фронт WebSocket и выбор о сигнале сервера из свежего снимка в открытую страницу настроек конфигурации.
    private void RefreshOpenTransportFront()
    {
        if (ConfigTransport is not { } transport)
        {
            return;
        }

        var item = Configs.FirstOrDefault(c => string.Equals(c.Name, transport.ConfigName, StringComparison.Ordinal));
        if (item is null)
        {
            return;
        }

        transport.RefreshNetworkValues(item.ResolvedMtu, item.Ipv6Available);
        transport.RefreshProxyEndpoint(item.Endpoint);
        SeedProxyChoice(transport);
        transport.WebSocketOpen = item.WebSocketOffered;
        transport.WebSocketManual = item.WebSocketManual;
        transport.SignalOffered = item.SignalOffered;
        transport.ServerListsOnly = item.ServerListsOnly;
        transport.ServerOurs = item.ServerOurs;
        transport.Settled(item.VpnDnsShown, item.VpnDnsNetwork, item.ServerDns, item.DefaultDns, item.DefaultDnsNetwork);
    }

    private void SeedProxyChoice(ConfigTransportViewModel transport)
    {
        _transportEntries.TryGetValue(transport.ConfigName, out var entry);
        transport.ApplyServicesPort(entry?.ServicesPort ?? 0, entry?.DefaultServicesPort ?? 0);
        if (entry is not null)
        {
            transport.ApplyProfile(entry);
            transport.TunEditor?.Apply(entry.XrayTun);
            if (entry.IsXray)
            {
                return;
            }
        }

        transport.ApplyProxyCatalog(_transportProxies, entry?.TransportProxy, entry?.TransportProxyChosen ?? false, entry?.TransportProxyEnabled ?? true, entry?.TransportProxyAutomatic ?? false);
        transport.ApplyProxyPlan(entry?.TransportProxyPlan);
        transport.ApplyRunningProxy(entry?.RunningTransport, entry is not null && Running(entry.Status));
    }

    internal bool UsesRunningProxy(ProxyReference? reference) => reference is not null
        && _transportEntries.Values.Any(entry => (entry.RunningTransport is { } actual ? actual.Reference : entry.TransportProxy) == reference
            && Running(entry.Status));

    internal bool RunningProxyTargetChanged(ProxyReference? reference, Func<string, int, bool> changed) => reference is not null
        && _transportEntries.Values.Where(entry => (entry.RunningTransport is { } actual ? actual.Reference : entry.TransportProxy) == reference
            && Running(entry.Status)).Any(entry =>
        {
            if (entry.RunningTransport is { } actual)
            {
                return changed(actual.TargetHost, actual.TargetPort);
            }

            var config = "[Peer]\nEndpoint = " + entry.Endpoint;
            return changed(ConfigServices.Host(config), ConfigServices.EndpointPort(config));
        });

    private bool IsRunningConfig(string config) => _transportEntries.TryGetValue(config, out var entry) && Running(entry.Status);

    private static bool Running(string status) => status is ConnectionStatus.Connected or ConnectionStatus.Connecting;

    // Subscribe the open-config editors' dirty signal so the footer Save/Cancel bar tracks their state.
    partial void OnConfigExportChanged(ExportDialogViewModel? oldValue, ExportDialogViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.DirtyChanged -= OnEditScopeDirty;
        }

        if (newValue is not null)
        {
            newValue.DirtyChanged += OnEditScopeDirty;
        }

        RefreshEditBar();
    }

    partial void OnConfigTransportChanged(ConfigTransportViewModel? oldValue, ConfigTransportViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.DirtyChanged -= OnEditScopeDirty;
            if (oldValue.TunEditor is { } editor)
            {
                editor.DirtyChanged -= OnEditScopeDirty;
            }
            oldValue.OpenProxyRequested -= OpenTransportProxy;
            oldValue.ProxyListRequested -= OpenConfigProxyList;
            oldValue.ProbeChanged -= OnEditScopeDirty;
            oldValue.CancelProbe();
            oldValue.StopSelectedProxyChecks();
        }

        if (newValue is not null)
        {
            newValue.DirtyChanged += OnEditScopeDirty;
            if (newValue.TunEditor is { } editor)
            {
                editor.DirtyChanged += OnEditScopeDirty;
            }
            newValue.OpenProxyRequested += OpenTransportProxy;
            newValue.ProxyListRequested += OpenConfigProxyList;
            newValue.ProbeChanged += OnEditScopeDirty;
        }

        RefreshEditBar();
    }

    private void OpenTransportProxy(ProxyReference reference) => _host.ShowTransportProxy(reference, OpenConfig);
    private void OpenDraftTransportProxy(ProxyReference reference) => _host.ShowTransportProxy(reference, string.Empty);
    private void OpenConfigProxyList(ConfigTransportViewModel context) => _host.ShowConfigProxies(context);

    partial void OnSectionTransportChanged(ConfigTransportViewModel? oldValue, ConfigTransportViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.OpenProxyRequested -= OpenDraftTransportProxy;
            oldValue.ProxyListRequested -= OpenConfigProxyList;
            oldValue.ProbeChanged -= OnEditScopeDirty;
            oldValue.CancelProbe();
        }

        if (newValue is not null)
        {
            newValue.OpenProxyRequested += OpenDraftTransportProxy;
            newValue.ProxyListRequested += OpenConfigProxyList;
            newValue.ProbeChanged += OnEditScopeDirty;
        }

        RefreshEditBar();
    }

    partial void OnIsCreatingSectionConfigChanged(bool value)
    {
        History = null;
        RefreshEditBar();
    }

    // The rename field changed: clear a stale validation line (#3) and refresh the Save bar.
    partial void OnConfigRenameChanged(string value)
    {
        ConfigRenameStatus = string.Empty;
        RefreshEditBar();
    }

    // Editing the new-config name or text clears a stale validation / status line (#3).
    partial void OnSectionConfigNameChanged(string value) => SectionConfigStatus = string.Empty;

    partial void OnSectionConfigTextChanged(string value)
    {
        SectionConfigStatus = string.Empty;
        XraySubscriptionUnavailable = false;
        OnPropertyChanged(nameof(SectionIsSubscription));
        OnPropertyChanged(nameof(SectionSubscriptionInsecure));
        OnPropertyChanged(nameof(ShowSectionTransport));
        value ??= string.Empty;
        DraftDetails = XrayDetails.Read(value);
        var trimmed = value.Trim();
        var isXray = XrayClientProfile.IsConfig(trimmed);
        SectionTransport?.SetXray(isXray);
        if (VpnLinkCodec.TryDecode(value) is { } imported)
        {
            SeedSectionNameFromConfig(imported);
            if (isXray)
            {
                return;
            }

            SectionTransport?.SeedEndpoint(VpnLinkCodec.HostName(imported.ConfText) ?? string.Empty, WsEndpoint.FrontOf(imported.ConfText));
            SectionTransport?.SeedProxyTarget(imported.ConfText);
            return;
        }

        if (SubscriptionCodec.LooksLikeAddress(value))
        {
            SeedSectionNameFromAddress(value);
        }
    }

    private void ReconcileConfigOptions()
    {
        var rows = Configs.ToDictionary(row => row.Name, StringComparer.Ordinal);
        ReconcileOptions(HomeConfigOptions, 1, rows);
        ReconcileOptions(ProbeConfigOptions, 0, rows);
    }

    private void ReconcileOptions(
        ObservableCollection<ConfigChoice> options,
        int head,
        IReadOnlyDictionary<string, ConfigItemViewModel> rows)
    {
        for (var i = options.Count - 1; i >= head; i--)
        {
            var option = options[i];
            if (!rows.TryGetValue(option.Name, out var row) || !ReferenceEquals(row, option.Config))
            {
                options.RemoveAt(i);
            }
        }

        for (var i = 0; i < _configNames.Count; i++)
        {
            var config = rows[_configNames[i]];
            var slot = head + i;
            var existing = options.Skip(head).FirstOrDefault(option => ReferenceEquals(option.Config, config));
            if (existing is null)
            {
                var choice = new ConfigChoice(config);
                var insertAt = Math.Min(slot, options.Count);
                options.Insert(insertAt, choice);
                continue;
            }

            var index = options.IndexOf(existing);
            if (index != slot)
            {
                options.Move(index, slot);
            }
        }
    }

    internal async Task<IpcAck> ImportConfigAsync(string name, string confText)
    {
        return await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpImportConfig, [name, confText]));
    }

    /// <summary>
    /// Импортирует брошенный драгом конфиг: уникализирует имя, добавляет в каталог и открывает.
    /// </summary>
    public async Task<bool> ImportDroppedConfigAsync(VpnLinkCodec.Imported imported, ISet<string> reserved, string? fileName = null)
    {
        // Name rule mirrors the file picker: the config's own name, else the dropped file name, else the default.
        var name = !string.IsNullOrWhiteSpace(imported.Name)
            ? UniqueName.Resolve(imported.Name!, reserved)
            : !string.IsNullOrWhiteSpace(fileName)
                ? UniqueName.Resolve(fileName!, reserved)
                : DefaultConfigName(imported.ConfText, reserved);

        var ack = await ImportConfigAsync(name, imported.ConfText);
        if (!ack.Ok)
        {
            return false;
        }

        name = ack.ImportedConfig ?? name;
        reserved.Add(name);
        if (!IsCreatingSectionConfig && !IsEditDirty)
        {
            _pendingOpenConfig = name;
            ResolvePendingOpenConfig();
        }

        return true;
    }

    /// <summary>
    /// Импорт брошенных драгом файлов: в каталог берутся только конфигурации.
    /// </summary>
    [RelayCommand]
    private async Task DropFiles(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return;
        }

        var taken = new HashSet<string>(ConfigNames, StringComparer.Ordinal);
        var imported = 0;
        var bundle = 0;
        var rejected = 0;
        var blockedXray = false;

        foreach (var path in paths)
        {
            var item = await ImportDispatcher.ClassifyFileAsync(path);
            if (item.Kind == DroppedKind.Bundle)
            {
                bundle++;
            }
            else if (item.Config is { } config && XrayLinkCodec.IsImportBlocked(config.ConfText, _supportsXray))
            {
                blockedXray = true;
            }
            else if (item.Kind == DroppedKind.VpnConfig && await ImportDroppedConfigAsync(item.Config!, taken, Path.GetFileNameWithoutExtension(path)))
            {
                imported++;
            }
            else
            {
                rejected++;
            }
        }

        var notice = ImportDispatcher.Notice(imported, "Drop_ImportedConfigs", bundle, rejected, blockedXray);
        _host.Home.ShowNotice(notice);
    }

    /// <summary>
    /// Stores the order a drag left the server list in.
    /// </summary>
    [RelayCommand]
    private async Task ApplyOrder()
    {
        MergeGroupOrder();
        var names = Configs.Select(config => config.Name).ToList();
        _pendingOrder = names;
        var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpReorderConfigs, names));
        if (!ack.Ok)
        {
            _pendingOrder = null;
            _host.Home.ShowNotice(IpcMessage.TryParse(ack.Message, out var key, out var args)
                ? Loc.Instance.Get(key, args)
                : ack.Message);
        }
    }

    internal async Task<IpcAck> RemoveConfigAsync(string name)
    {
        return await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpRemoveConfig, [name]));
    }

    /// <summary>
    /// Removes a configuration the user may be sitting on: a tunnel bound to it goes down first and the
    /// selection moves to the neighbour, so the active one deletes like any other. What was running keeps
    /// running, on the server that is left. A refused disconnect still runs the removal, to answer with the
    /// agent's own reason.
    /// </summary>
    internal async Task<IpcAck> DeleteConfigAsync(string name)
    {
        var carried = _host.Home.IsTunnelActive
            && string.Equals(_host.Home.BoundTarget, name, StringComparison.Ordinal);
        var next = default(string);
        if (await _host.Home.EnsureDisconnectedAsync(name))
        {
            next = await _host.Home.MoveSelectionOffAsync(name);
        }

        var ack = await RemoveConfigAsync(name);
        if (ack.Ok)
        {
            // Подписка, оставшаяся без узлов, уходит вместе с конфигурацией.
            await LoadSubscriptionsAsync();
        }

        if (!ack.Ok || !carried || next is not { Length: > 0 } target)
        {
            return ack;
        }

        await _host.Home.ToggleConfigConnectionAsync(target, true);
        _host.Home.ShowNotice(Loc.Instance.Get("Main_NoticeTunnelMoved", target));
        return ack;
    }

    // The config Delete trigger (#147): the agent refuses while the config is the running target; the refusal
    // reason surfaces on confirm. Arm the inline confirm/cancel pair.
    [RelayCommand]
    private void RequestDeleteOpenConfig()
    {
        if (OpenConfig is null)
        {
            return;
        }

        ConfigDeleteStatus = string.Empty;
        ConfigDeletePending = true;
    }

    // Inline Cancel: disarm the config delete confirm.
    [RelayCommand]
    private void CancelDeleteConfig()
    {
        ConfigDeletePending = false;
        ConfigDeleteStatus = string.Empty;
    }

    // Inline Confirm: perform the delete. The selection and a tunnel bound to the config are taken off it first,
    // and a refusal surfaces its reason. On success the section returns to the catalogue.
    [RelayCommand]
    private async Task ConfirmDeleteOpenConfig()
    {
        ConfigDeletePending = false;
        if (OpenConfig is null)
        {
            return;
        }

        var config = OpenConfig;
        var ack = await DeleteConfigAsync(config);
        if (!ack.Ok)
        {
            ConfigDeleteStatus = ack.Message;
            return;
        }

        OpenConfig = null;
    }

    // Commit the open config's rename through the agent. Keyed by the current name; on OK it
    // pins _pendingOpenConfig so the next snapshot re-opens the renamed row. An empty name is rejected (the item
    // stays dirty and the field shows its required-warning).
    private async Task<bool> CommitConfigRenameAsync()
    {
        var current = OpenConfig;
        if (current is null)
        {
            return true;
        }

        var next = (ConfigRename ?? string.Empty).Trim();
        if (next.Length == 0)
        {
            ConfigRenameStatus = Loc.Instance.Get("Main_RequiredEmptyWarning");
            return false;
        }

        if (string.Equals(next, current, StringComparison.Ordinal))
        {
            return true;
        }

        ConfigRenameStatus = string.Empty;
        var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpRenameConfig, [current, next]));
        if (ack.Ok)
        {
            _baseConfigRename = next;
            _pendingOpenConfig = next;
            return true;
        }

        ConfigRenameStatus = ack.Message;
        return false;
    }

    // Config settings section: standalone "+ Новая конфигурация" import (file / QR-scan / manual, all inline).

    [RelayCommand]
    private void BeginSectionConfig()
    {
        // Remember the open config so Cancel restores it (or «- не выбрано -»). Close it so only the create form shows.
        _configBeforeCreate = OpenConfig;
        OpenConfig = null;
        // Drop any just-saved pending open so a re-opened form does not resolve it into the manage panel.
        _pendingOpenConfig = null;
        // Pre-fill a unique default name (#117) so the required-name field is never empty
        // on open; the user can accept it or type over it. Clearing it turns the box red and blocks the save.
        // Remember the default so an import can still overwrite it with the config's own name (SectionConfigNameIsDefault).
        _sectionConfigDefaultName = UniqueConfigName();
        _sectionAddressName = string.Empty;
        SectionConfigName = _sectionConfigDefaultName;
        SectionConfigText = string.Empty;
        SectionConfigStatus = string.Empty;
        ImportMethod = ConfigImportMethod.Picker;
        SectionScan = null;
        SectionTransport = NewSectionTransport();
        IsCreatingSectionConfig = true;
    }

    // Transport editor of a config that does not exist yet: defaults, and the front of the settings until its
    // server is asked.
    private ConfigTransportViewModel NewSectionTransport()
    {
        var transport = new ConfigTransportViewModel(_connection, string.Empty, false, 0, false, webSocketOpen: true, webSocketManual: true, ipv6Mode: Ipv6Mode.Auto);
        transport.ApplyProxyCatalog(_transportProxies, null, false);
        return transport;
    }

    // Discards the create-form draft. Called when the import section is left (tab switch / home) and on disconnect.
    private void CancelSectionConfig()
    {
        IsCreatingSectionConfig = false;
        _sectionAddressName = string.Empty;
        SectionConfigName = string.Empty;
        SectionConfigText = string.Empty;
        SectionConfigStatus = string.Empty;
        ImportMethod = ConfigImportMethod.Picker;
        SectionScan = null;
        SectionTransport = null;
    }

    // Открывает черновик, если он ещё не начат: способ выбирается в шторке «Добавить», а не вкладкой.
    private void EnsureSectionConfig()
    {
        if (!IsCreatingSectionConfig)
        {
            BeginSectionConfig();
        }
    }

    /// <summary>
    /// Открывает черновик под разобранный файл или снимок.
    /// </summary>
    public void BeginImportDraft()
    {
        EnsureSectionConfig();
        ImportMethod = ConfigImportMethod.Manual;
    }

    // Способ «Создать вручную».
    [RelayCommand]
    private void BeginManualImport()
    {
        BeginImportDraft();
    }

    // Способ «Сканировать QR-код».
    [RelayCommand]
    private void BeginCameraImport()
    {
        if (!QrCameraScannerHost.IsAvailable)
        {
            return;
        }

        EnsureSectionConfig();
        SectionScan = new ScanViewModel(ApplyScannedText);
        ImportMethod = ConfigImportMethod.Camera;
    }

    /// <summary>
    /// Кладёт в черновик прочитанный текст: адрес подписки либо конфигурацию.
    /// </summary>
    public bool ApplyImportText(string text, string? fileName = null)
    {
        return ApplyRecognized(ImportCodec.Recognize(text), text, fileName);
    }

    /// <summary>
    /// Кладёт в черновик текст, снятый с QR. Нераспознанный оставляет черновик прежним.
    /// </summary>
    public bool ApplyScannedText(string text)
    {
        var recognized = ImportCodec.RecognizeQr(text);
        if (recognized.Kind == ImportKind.Unknown)
        {
            return false;
        }

        ApplyRecognized(recognized, text, null);
        return true;
    }

    /// <summary>
    /// Открывает черновик под текст, переданный другой программой.
    /// </summary>
    public void ImportFromOutside(string text)
    {
        if (!_catalogueKnown)
        {
            _outsideText = text;
            EnterSection();
            return;
        }

        BeginImportDraft();
        if (!ApplyScannedText(text))
        {
            ApplyImportText(text);
        }
    }

    // Заполняет черновик разобранным текстом; нераспознанное остаётся в поле под сообщением.
    private bool ApplyRecognized(ImportCodec.Recognized recognized, string text, string? fileName)
    {
        SectionScan = null;
        ImportMethod = ConfigImportMethod.Manual;
        if (recognized.Kind == ImportKind.Subscription)
        {
            SeedSectionNameFromAddress(recognized.Address);
            SectionConfigText = recognized.Address;
            SectionConfigStatus = string.Empty;
            return true;
        }

        if (recognized.Config is { } imported)
        {
            SeedSectionNameFromConfig(imported, fileName);
            SectionConfigText = imported.ConfText;
            SectionConfigStatus = string.Empty;
            return true;
        }

        SectionConfigText = text;
        SectionConfigStatus = Loc.Instance.Get("MainVm_ConfigNotRecognized");
        return false;
    }

    // Footer Save/Cancel: the same bar serves the import draft and the open-config edits.
    [RelayCommand]
    private async Task SaveSection()
    {
        if (IsCreatingSectionConfig)
        {
            await SaveSectionConfig();
        }
        else
        {
            await SaveConfigEdit();
        }
    }

    // Footer Cancel: an import draft is dropped whole and the section returns to the open configuration; an
    // open-config edit reverts to its baseline.
    [RelayCommand]
    private void CancelSection()
    {
        if (IsCreatingSectionConfig)
        {
            AbandonCreate();
        }
        else if (IsSectionSource)
        {
            ConfigExport?.Revert();
        }
        else if (IsSectionTun)
        {
            ConfigTransport?.TunEditor?.Revert();
        }
        else
        {
            CancelConfigEdit();
        }
    }

    // Footer Save (open config): commit the dirty .conf text, transport, and rename atomically. A rejected step
    // surfaces its own reason and leaves the rest pending. Order: rename last so the .conf / transport ops still
    // key by the old name.
    private async Task SaveConfigEdit()
    {
        if (OpenConfig is null)
        {
            return;
        }

        if (!IsSectionTun && CanEditConfigText && ConfigExport is { IsDirty: true } export)
        {
            if (!await export.CommitAsync())
            {
                RefreshEditBar();
                return;
            }

            RefreshVpnPriorities(force: true);
            if (IsRunningConfig(OpenConfig))
            {
                _host.ArmReconnectPrompt();
            }
        }

        if (IsSectionSource)
        {
            RefreshEditBar();
            return;
        }

        if (ConfigTransport?.TunEditor is { IsDirty: true } tun)
        {
            if (!await tun.CommitAsync())
            {
                return;
            }

            if (IsRunningConfig(OpenConfig))
            {
                _host.ArmReconnectPrompt();
            }
        }

        if (IsSectionTun)
        {
            RefreshEditBar();
            return;
        }

        if (ConfigTransport is { IsDirty: true } transport)
        {
            var reconnect = transport.ConnectionChanged && IsRunningConfig(OpenConfig);
            if (!await transport.CommitAsync())
            {
                RefreshEditBar();
                return;
            }

            transport.CaptureBaseline();
            if (reconnect)
            {
                _host.ArmReconnectPrompt();
            }
        }

        if (RenameDirty && !await CommitConfigRenameAsync())
        {
            RefreshEditBar();
            return;
        }

        RefreshEditBar();
    }

    // Footer Cancel (open config): revert the .conf text, transport, and rename to their loaded baseline.
    private void CancelConfigEdit()
    {
        ConfigExport?.Revert();
        ConfigTransport?.Revert();
        ConfigTransport?.TunEditor?.Revert();
        ConfigRename = _baseConfigRename;
        ConfigRenameStatus = string.Empty;
        RefreshEditBar();
    }

    // Discard the create draft when the config section is left for another one.
    public void AbandonCreate()
    {
        if (IsCreatingSectionConfig)
        {
            CancelSectionConfig();
            OpenConfig = _configBeforeCreate;
        }
    }

    // Stops the live scanner when the create form leaves view (section change / home / hide). The draft falls back
    // to manual entry: a method-less draft shows a name box over nothing.
    public void StopScan()
    {
        if (ImportMethod == ConfigImportMethod.Camera)
        {
            SectionScan = null;
            ImportMethod = ConfigImportMethod.Manual;
        }
    }

    // Adds the recognised config to the catalogue and opens it (via _pendingOpenConfig on the next snapshot).
    // Returns whether the import succeeded.
    private async Task<bool> SaveSectionConfig()
    {
        // Re-entrancy guard: the import below is awaited while the form is still open and populated; guard against
        // a second overlapping save re-entering here and importing the config twice (#118 review). UI-thread only.
        if (_sectionConfigSaving)
        {
            return false;
        }

        if (ShowXrayImportNotice)
        {
            return false;
        }

        if (SubscriptionCodec.LooksLikeAddress(SectionConfigText))
        {
            return await SaveSectionSubscription();
        }

        var imported = VpnLinkCodec.TryDecode(SectionConfigText);
        if (imported is null)
        {
            SectionConfigStatus = Loc.Instance.Get("MainVm_ConfigNotRecognized");
            return false;
        }

        var name = !SectionConfigNameIsDefault
            ? SectionConfigName.Trim()
            : (!string.IsNullOrWhiteSpace(imported.Name) ? UniqueName.ResolveParen(imported.Name!.Trim(), _configNames) : DefaultConfigName(imported.ConfText, _configNames));

        // A taken name is refused, never overwritten: the configuration behind it holds its own keys.
        if (_configNames.Contains(name, StringComparer.Ordinal)
            && !XrayLinkCodec.TrySplitHello(imported.ConfText, out _, out _))
        {
            SectionConfigStatus = Loc.Instance.Get("MainVm_ConfigNameTaken", name);
            return false;
        }

        // The transport is checked before the import, so a bad port / MTU is reported while the form still
        // holds everything the user typed.
        if (SectionTransport is { } draft && !draft.CanCommit())
        {
            return false;
        }

        var firstOfAll = _configNames.Count == 0;
        _sectionConfigSaving = true;
        try
        {
            var ack = await ImportConfigAsync(name, imported.ConfText);
            if (!ack.Ok)
            {
                SectionConfigStatus = ack.Message;
                return false;
            }

            name = ack.ImportedConfig ?? name;
            // Первая конфигурация каталога сразу становится выбранной - выбирать больше не из чего.
            if (firstOfAll)
            {
                await _host.Home.AdoptFirstConfigAsync(name);
            }

            // The drafted proxy / MTU / IPv6 now have a configuration to sit on.
            if (ack.ImportedConfig is null && SectionTransport is { IsDirty: true } transport)
            {
                transport.Retarget(name);
                await transport.CommitAsync();
            }

            IsCreatingSectionConfig = false;
            SectionConfigName = string.Empty;
            SectionConfigText = string.Empty;
            SectionConfigStatus = string.Empty;
            SectionTransport = null;
            // Open the just-imported config once its row lands in the next snapshot, so the transport editor
            // seeds from the real config row rather than all-defaults (the row is not in Configs yet here).
            _pendingOpenConfig = name;
            ResolvePendingOpenConfig();

            return true;
        }
        finally
        {
            _sectionConfigSaving = false;
        }
    }

    // Заводит подписку по адресу из черновика: конфигурации приносит она сама, поэтому форма просто закрывается.
    private async Task<bool> SaveSectionSubscription()
    {
        if (_sectionConfigSaving)
        {
            return false;
        }

        var url = SectionConfigText.Trim();
        var entered = SectionConfigName.Trim();

        // Имя, введённое поверх взятого из адреса, получает и конфигурация, если подписка принесёт одну.
        var typed = !SectionConfigNameIsDefault && !string.Equals(entered, _sectionAddressName, StringComparison.Ordinal);
        var name = typed ? entered : SuggestedSubscriptionName(url);
        _sectionConfigSaving = true;
        IsLoadingSubscription = true;
        SectionConfigStatus = string.Empty;
        XraySubscriptionUnavailable = false;
        try
        {
            var command = new IpcCommand(IpcContract.OpAddSubscription, typed ? [url, name, name] : [url, name]);
            var ack = await _connection.SendCommandRawAsync(command);
            if (!ack.Ok && !ack.SubscriptionSaved)
            {
                if (IpcMessage.TryParse(ack.Message, out var key, out var args))
                {
                    if (key == XrayLinkCodec.ImportUnavailableMessageKey)
                    {
                        XraySubscriptionUnavailable = IsCreatingSectionConfig && url == SectionConfigText.Trim();
                    }
                    else
                    {
                        SectionConfigStatus = Loc.Instance.Get(key, args);
                    }
                }
                else
                {
                    SectionConfigStatus = ack.Message;
                }

                return false;
            }

            IsCreatingSectionConfig = false;
            SectionConfigName = string.Empty;
            SectionConfigText = string.Empty;
            SectionConfigStatus = string.Empty;
            SectionTransport = null;
            await LoadSubscriptionsAsync();
            return true;
        }
        finally
        {
            _sectionConfigSaving = false;
            IsLoadingSubscription = false;
        }
    }

    // Имя подписки, пока в поле стоит дефолт: хост её адреса.
    private void SeedSectionNameFromAddress(string url)
    {
        if (!SectionConfigNameIsDefault && !string.Equals(SectionConfigName, _sectionAddressName, StringComparison.Ordinal))
        {
            return;
        }

        var suggested = SuggestedSubscriptionName(url);
        if (suggested.Length > 0)
        {
            _sectionAddressName = suggested;
            SectionConfigName = suggested;
        }
    }

    private string SuggestedSubscriptionName(string url)
    {
        var host = SubscriptionCodec.AddressName(url);
        var bound = _transportEntries.Values.Select(entry => entry.Subscription);
        var taken = _subscriptionNames.Concat(bound);
        return UniqueName.ResolveParen(host, taken);
    }

    private string UniqueConfigName()
    {
        // Include a just-imported config that has not yet landed in _configNames (it arrives on the next
        // snapshot via _pendingOpenConfig), so re-opening the create form before the snapshot does not
        // propose the same default a second time (#117 review).
        var taken = _pendingOpenConfig is { } pending ? _configNames.Append(pending) : _configNames;
        return UniqueDefaultName(Loc.Instance.Get("MainVm_NewConfigDefaultName"), taken);
    }

    // A unique default name for a new config (#117): a new item is pre-named so the
    // required-name field is never empty on open; "<base>", then "<base> 2", "<base> 3"…
    private static string UniqueDefaultName(string baseName, IEnumerable<string> taken)
    {
        var existing = taken.ToHashSet(StringComparer.Ordinal);
        if (!existing.Contains(baseName))
        {
            return baseName;
        }

        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (!existing.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>
    /// Заполняет имя создаваемого конфига из распознанного конфига, пока в поле стоит дефолт: своё имя, иначе
    /// имя файла, иначе хост без порта (дедуп " (N)").
    /// </summary>
    public void SeedSectionNameFromConfig(VpnLinkCodec.Imported imported, string? fileName = null)
    {
        if (!SectionConfigNameIsDefault)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(imported.Name))
        {
            SectionConfigName = UniqueName.ResolveParen(imported.Name!.Trim(), _configNames);
            return;
        }

        if (!string.IsNullOrWhiteSpace(fileName))
        {
            SectionConfigName = UniqueName.ResolveParen(fileName!.Trim(), _configNames);
            return;
        }

        var host = VpnLinkCodec.HostName(imported.ConfText);
        if (!string.IsNullOrWhiteSpace(host))
        {
            SectionConfigName = UniqueName.ResolveParen(host!, _configNames);
        }
    }

    // Имя по умолчанию для конфига без своего имени и имени файла: хост без порта, иначе локализованный дефолт.
    private string DefaultConfigName(string confText, IEnumerable<string> taken)
    {
        var host = VpnLinkCodec.HostName(confText);
        var baseName = !string.IsNullOrWhiteSpace(host) ? host! : Loc.Instance.Get("MainVm_NewConfigDefaultName");
        return UniqueName.ResolveParen(baseName, taken);
    }
}

/// <summary>
/// Config create-form import method.
/// </summary>
internal enum ConfigImportMethod
{
    Picker,
    Manual,
    Camera,
}

/// <summary>
/// Config screen manage sub-section.
/// </summary>
internal enum ConfigSection
{
    Config,
    Export,
    Source,
    Tun,
    Routes,
}
