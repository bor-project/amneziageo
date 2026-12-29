using System.Collections.ObjectModel;
using System.Globalization;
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
/// Routing screen: the routing-list catalogue, the top Settings / Import / Export menu, the rule/per-routing
/// editors, the import create-form, and list CRUD. The shared catalogue lives on the shell, reached through
/// <c>_host</c>.
/// </summary>
internal partial class RoutingViewModel : ViewModelBase
{
    private readonly MainWindowViewModel _host;
    private readonly IAgentConnection _connection;
    private readonly UiPreferences _prefs;

    private const string GeoIpPrefix = "geoip:";

    // Сколько найденных регионов показывает список.
    private const int RegionLimit = 60;

    private long? _pendingEditRoutingListId;

    // Регионы, по которым разворачиваются правила наборов.
    private readonly List<string> _presetRegions = [];

    // Коды geoip из гео-баз, прочитанные один раз на экран выбора.
    private readonly List<string> _geoRegions = [];

    // Ставит сохранённый черновик набора действующим списком.
    private bool _assignAfterSave;

    // Определение региона: посев набора ждёт его результата.
    private Task? _regionProbe;

    private IReadOnlyList<long>? _pendingOrder;

    // Set once the agent has reported its catalogue; until then an empty one only means "not loaded".
    private bool _catalogueKnown;

    // Строки каталога из прошлого снимка: по ним видно, что список «Только чтение» сменил версию.
    private Dictionary<long, RoutingListEntry> _shownEntries = new();

    // Открытый список «Только чтение» сменил версию, пока шла загрузка: его перечитывают после неё.
    private bool _rereadAfterLoad;

    // Состояние туннеля из снимка: по нему видно, идёт ли маршрутизация по выбранному списку прямо сейчас.
    private string _boundStatus = ConnectionStatus.Disconnected;

    // Set while the section waits for that first report.
    private bool _enterDeferred;
    // The list open before "+ Импорт" so Cancel restores it.
    private RoutingListSummaryViewModel? _listBeforeCreate;

    // Narrow-window layout flag, pushed by the shell.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    private bool _isCompact;

    // Width of the pane the catalogue stands in, pushed by the view. The settings screen keeps the rail
    // beside the pane, so a window wide enough for two columns leaves the pane too narrow for them.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    private double _paneWidth;

    // Whether this section is the one currently shown, pushed by the shell; gates the footer Save bar.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    private bool _isActiveSection;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRoutingEditor))]
    private RoutingListEditorViewModel? _routingEditor;

    [ObservableProperty]
    private RoutingSettingsViewModel? _routingSettings;

    // What the agent last reported taking, so an editor built between snapshots opens on those values.
    private string _localDoh = string.Empty;

    // Порог таблицы маршрутов из снимка агента; 0, где агент его не принимает.
    private int _splitRouteLimit;

    [ObservableProperty]
    private bool _sectionLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenListActive))]
    [NotifyPropertyChangedFor(nameof(UseOpenList))]
    [NotifyPropertyChangedFor(nameof(DeleteListPrompt))]
    [NotifyPropertyChangedFor(nameof(OpenListLocked))]
    [NotifyPropertyChangedFor(nameof(OpenListLockTip))]
    private RoutingListSummaryViewModel? _editRoutingList;

    // The configuration standing up whose server allows none but its own routing lists, and those lists.
    private string _serverListsOf = string.Empty;
    private bool? _requiredRouting;
    private IReadOnlyList<long> _serverLists = [];

    // What the switch of the open list shows for a moment while a press the server holds is taken back.
    private bool? _openListEcho;

    // What the device found for each app:<name> of the routing lists, as the agent last reported it.
    private IReadOnlyDictionary<string, IReadOnlyList<string>>? _foundApps;

    // The routing list every config uses, mirrored from the snapshot; null leaves each config on its own settings.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOpenListActive))]
    [NotifyPropertyChangedFor(nameof(UseOpenList))]
    private long? _selectedRoutingListId;

    [ObservableProperty]
    private bool _routingDeletePending;

    [ObservableProperty]
    private string _routingDeleteStatus = string.Empty;

    [ObservableProperty]
    private bool _hasRoutingLists;

    // Manage sub-section shown by the top menu (Settings vs Export). Import is IsCreatingSectionRouting.
    [ObservableProperty]
    private RoutingSection _manageSection = RoutingSection.Settings;

    // True while the "+ Импорт" create draft is open.
    [ObservableProperty]
    private bool _isCreatingSectionRouting;

    // Import create-form method (picker / manual editor / live scanner).
    [ObservableProperty]
    private RoutingImportMethod _importMethod = RoutingImportMethod.Picker;

    // Live QR scanner for the import form; non-null only while the camera method is active.
    [ObservableProperty]
    private ScanViewModel? _sectionScan;

    /// <summary>
    /// Routing-list catalogue.
    /// </summary>
    public ObservableCollection<RoutingListSummaryViewModel> RoutingLists { get; } = [];

    /// <summary>
    /// Имена сохранённых списков маршрутизации.
    /// </summary>
    public IReadOnlyList<string> ListNames => RoutingLists.Select(r => r.Name).ToList();

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingViewModel(MainWindowViewModel host, IAgentConnection connection, UiPreferences prefs)
    {
        _host = host;
        _connection = connection;
        _prefs = prefs;
        Loc.Instance.CultureChanged += OnCultureChanged;
        LoadPresetRegions();
    }

    // Регионы набора: ручной выбор, иначе определённый прежде, иначе настройка системы.
    private void LoadPresetRegions()
    {
        var saved = RegionCodes(_prefs.PresetRegions);
        if (saved.Count == 0)
        {
            saved = RegionCodes(_prefs.RegionAuto);
        }

        if (saved.Count == 0 && RegionProbe.BySystem() is { Length: > 0 } system)
        {
            saved.Add(system);
        }

        _presetRegions.AddRange(saved);
    }

    private static List<string> RegionCodes(string line) => line
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(code => code.ToLowerInvariant())
        .Distinct(StringComparer.Ordinal)
        .ToList();

    private void EnsureRegionDetected()
    {
        _regionProbe ??= DetectRegionAsync();
    }

    // Регион устройства: внешний адрес, сотовая сеть, часовой пояс, система. Ручной выбор он не трогает.
    private async Task DetectRegionAsync()
    {
        // До принятия условий регион ищется без сети.
        var code = await RegionProbe.DetectAsync(
            !string.Equals(_boundStatus, ConnectionStatus.Connected, StringComparison.Ordinal) && LegalTexts.Accepted(_prefs),
            CancellationToken.None);

        if (code.Length == 0 || _prefs.PresetRegions.Length > 0)
        {
            return;
        }

        if (!string.Equals(_prefs.RegionAuto, code, StringComparison.Ordinal))
        {
            _prefs.RegionAuto = code;
            _prefs.Save();
        }

        if (_presetRegions.Count == 1 && string.Equals(_presetRegions[0], code, StringComparison.Ordinal))
        {
            return;
        }

        _presetRegions.Clear();
        _presetRegions.Add(code);
        OnPropertyChanged(nameof(PresetRegionsLabel));
        RebuildRegionCards();
    }

    private void OnCultureChanged()
    {
        foreach (var list in RoutingLists)
        {
            list.RefreshLocalizedLabels();
        }

        RoutingEditor?.RefreshLocalizedLabels();
        OnPropertyChanged(nameof(DeleteListPrompt));
        OnPropertyChanged(nameof(PresetRegionsLabel));
        OnPropertyChanged(nameof(HomeRoutingTip));
        OnPropertyChanged(nameof(OpenListLockTip));
        RebuildRegionCards();
    }

    /// <summary>
    /// Набор способов оболочки: шторка «Добавить» / «Экспорт».
    /// </summary>
    public ActionSheetViewModel Sheet => _host.Sheet;

    /// <summary>
    /// Whether a rule editor exists (a list is selected or a new draft is open).
    /// </summary>
    public bool HasRoutingEditor => RoutingEditor is not null;

    // ---- Top menu sections (Settings / Import / Export), mirroring the Config screen. ----

    public bool IsSectionImport => IsCreatingSectionRouting;

    public bool IsSectionSettings => !IsCreatingSectionRouting && EditRoutingList is not null
        && RoutingEditor is not null && ManageSection == RoutingSection.Settings;

    public bool IsSectionExport => !IsCreatingSectionRouting && EditRoutingList is not null
        && RoutingEditor is not null && ManageSection == RoutingSection.Export;

    /// <summary>
    /// Стоит ли на экране «Дополнительно»: UDP, кеш, экспорт и удаление списка.
    /// </summary>
    public bool IsSectionAdvanced => !IsCreatingSectionRouting && EditRoutingList is not null
        && RoutingEditor is not null && ManageSection == RoutingSection.Advanced;

    /// <summary>
    /// Стоит ли на экране каталог карточек: кнопка на карточке открывает настройки списка, «назад» возвращает
    /// сюда.
    /// </summary>
    public bool IsSectionCatalogue => !IsCreatingSectionRouting && EditRoutingList is null && !ShowCatalogueLoader;

    /// <summary>
    /// Узка ли пана под карточки: меряется пана, а не окно вокруг неё.
    /// </summary>
    public bool IsNarrowPane => PaneWidth > 0 ? PaneWidth < UiLayout.CompactWidth : IsCompact;

    /// <summary>
    /// Сколько карточек стоит в строке каталога.
    /// </summary>
    public int CatalogColumns => IsNarrowPane ? 1 : 2;

    /// <summary>
    /// Стоят ли карточки одной колонкой во всю ширину.
    /// </summary>
    public bool ShowCardStack => IsSectionCatalogue && HasRoutingLists && PaneWidth > 0 && IsNarrowPane;

    /// <summary>
    /// Замощают ли карточки пану.
    /// </summary>
    public bool ShowCardGrid => IsSectionCatalogue && HasRoutingLists && PaneWidth > 0 && !IsNarrowPane;

    /// <summary>
    /// Delete-card prompt naming the open list.
    /// </summary>
    public string DeleteListPrompt => Loc.Instance.Get("Main_DeleteListPrompt", EditRoutingList?.Name ?? string.Empty);

    /// <summary>
    /// Есть ли что экспортировать.
    /// </summary>
    public bool CanExportOpenList => !IsCreatingSectionRouting && RoutingEditor is { IsNew: false };

    /// <summary>
    /// Whether the section loader is shown in place of the editor while an opened list loads (#193).
    /// </summary>
    public bool ShowSettingsLoader => IsSectionSettings && RoutingEditor is not null && SectionLoading;

    /// <summary>
    /// Whether the loaded settings rule + traffic editor is shown.
    /// </summary>
    public bool ShowSettingsEditor => IsSectionSettings && RoutingEditor is not null && !SectionLoading;

    /// <summary>
    /// Показан ли экран «Дополнительно» с настройками открытого списка.
    /// </summary>
    public bool ShowAdvancedEditor => IsSectionAdvanced && RoutingEditor is not null && !SectionLoading;

    /// <summary>
    /// Стоит ли внизу настроек списка карточка удаления.
    /// </summary>
    public bool ShowDeleteCard => IsSectionSettings && RoutingEditor is { IsNew: false } && !SectionLoading
        && EditRoutingList is not { ReadOnly: true };

    /// <summary>
    /// Whether the draft rule + traffic editor is shown: a list by hand, or a filled preset or import.
    /// </summary>
    public bool ShowImportEditor => IsSectionImport && (IsImportManual || IsImportDraft);

    /// <summary>
    /// Whether the import live QR scanner is shown.
    /// </summary>
    public bool ShowImportCamera => IsSectionImport && IsImportCamera;

    public bool IsImportManual => ImportMethod == RoutingImportMethod.Manual;

    public bool IsImportCamera => ImportMethod == RoutingImportMethod.Camera;

    public bool IsImportPresets => ImportMethod == RoutingImportMethod.Presets;

    public bool IsImportRegions => ImportMethod == RoutingImportMethod.Regions;

    public bool IsImportExternal => ImportMethod == RoutingImportMethod.External;

    public bool IsImportDraft => ImportMethod == RoutingImportMethod.Draft;

    /// <summary>
    /// Whether the mode and template lists stand over the form of the picked template.
    /// </summary>
    public bool ShowImportMethods => IsSectionImport && !ApplyingPreset
        && (IsImportPresets || IsImportManual || IsImportExternal);

    /// <summary>
    /// Whether the new-list frame is shown: the mode and template lists with their form, or the draft editor.
    /// </summary>
    public bool ShowImportFrame => ShowImportMethods || ShowImportEditor;

    /// <summary>
    /// Whether the ready-made preset form is shown.
    /// </summary>
    public bool ShowImportPresets => IsSectionImport && IsImportPresets && !ApplyingPreset;

    /// <summary>
    /// Стоит ли в форме набора поле региона.
    /// </summary>
    public bool ShowPresetRegion => SelectedTemplate?.Preset is { NeedsCountry: true };

    /// <summary>
    /// Стоит ли у заголовка раздела бейдж с режимом списка.
    /// </summary>
    public bool ShowListMode => RoutingSettings is not null && !SectionLoading
        && (IsSectionImport ? IsImportDraft : EditRoutingList is not null);

    /// <summary>
    /// Стоит ли у открытого списка предупреждение: через VPN идут все приложения или весь их UDP.
    /// </summary>
    public bool ShowListWarning => _prefs.RoutingWarnings && !SectionLoading && OpenListReach() is not ListReach.Named;

    /// <summary>
    /// Заголовок предупреждения открытого списка.
    /// </summary>
    public string ListWarningTitle => Loc.Instance.Get(OpenListReach() is ListReach.AllUdp ? "Main_AllUdpNoticeTitle" : "Main_AllAppsTitle");

    /// <summary>
    /// Текст предупреждения открытого списка: кто идёт через VPN и почему это важно.
    /// </summary>
    public string ListWarningText => Loc.Instance.Get(OpenListReach() is ListReach.AllUdp ? "Main_AllUdpNotice" : "Main_AllAppsNotice");

    /// <summary>
    /// Стоит ли у заголовка раздела плашка новой версии открытого списка.
    /// </summary>
    public bool ShowListUpdate => !IsCreatingSectionRouting && !SectionLoading && EditRoutingList is { HasUpdate: true };

    /// <summary>
    /// Стоит ли у заголовка раздела плашка «Только чтение» открытого списка.
    /// </summary>
    public bool ShowListReadOnly => !IsCreatingSectionRouting && !SectionLoading && EditRoutingList is { ReadOnly: true };

    /// <summary>
    /// Стоит ли у списка переключатель всего UDP.
    /// </summary>
    public bool ShowAllUdp => RoutingSettings is { UseGlobalProxy: false } && RoutingListSummaryViewModel.AllUdpSupported;

    /// <summary>
    /// Стоит ли под переключателем всего UDP порог таблицы маршрутов: агент его принимает.
    /// </summary>
    public bool ShowSplitRouteLimit => ShowAllUdp && RoutingSettings is { ShowSplitRouteLimit: true };

    /// <summary>
    /// Стоит ли переключатель всего UDP без порога.
    /// </summary>
    public bool ShowUdpWithoutLimit => ShowAllUdp && !ShowSplitRouteLimit;

    /// <summary>
    /// Показан ли экран выбора регионов.
    /// </summary>
    public bool ShowImportRegions => IsSectionImport && IsImportRegions && !ApplyingPreset;

    /// <summary>
    /// Стоит ли на экране лоадер применяемого набора.
    /// </summary>
    public bool ShowPresetLoader => IsSectionImport && ApplyingPreset;

    /// <summary>
    /// Регионы на экране выбора.
    /// </summary>
    public ObservableCollection<RegionItemViewModel> RegionCards { get; } = [];

    /// <summary>
    /// Выбранные регионы одной строкой.
    /// </summary>
    public string PresetRegionsLabel => _presetRegions.Count == 0
        ? Loc.Instance.Get("Preset_RegionNone")
        : string.Join(", ", _presetRegions.Select(RoutingPresets.RegionName));

    /// <summary>
    /// Поиск по регионам.
    /// </summary>
    [ObservableProperty]
    private string _regionSearch = string.Empty;

    /// <summary>
    /// Ждёт ли экран список регионов от агента.
    /// </summary>
    [ObservableProperty]
    private bool _regionsLoading;

    /// <summary>
    /// Сколько найденных регионов осталось за списком.
    /// </summary>
    [ObservableProperty]
    private string _regionsTrimmed = string.Empty;

    /// <summary>
    /// Идёт ли применение набора.
    /// </summary>
    [ObservableProperty]
    private bool _applyingPreset;

    /// <summary>
    /// Идёт ли сохранение списка.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _isSaving;

    /// <summary>
    /// Шаблоны режима нового списка: его наборы, свои правила и импорт.
    /// </summary>
    public ObservableCollection<RoutingTemplateItemViewModel> Templates { get; } = [];

    /// <summary>
    /// Шаблон, выбранный в списке.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowPresetRegion))]
    private RoutingTemplateItemViewModel? _selectedTemplate;

    // Идёт ли пересборка списка шаблонов.
    private bool _fillingTemplates;

    /// <summary>
    /// Whether a live camera QR scanner is available on this platform.
    /// </summary>
    public bool CameraScanAvailable => QrCameraScannerHost.IsAvailable;

    // ---- Footer Save/Cancel bar (#143): the open-list edits (rules + traffic) are held and committed atomically
    // on the footer Save, reverted on Cancel; the same footer serves the import draft. ----

    /// <summary>
    /// Whether the open-list editors hold uncommitted changes. Not gated on the sub-section, so the footer stays
    /// up when switching Settings ↔ Export with a pending edit.
    /// </summary>
    public bool IsEditDirty =>
        (RoutingEditor?.IsDirty ?? false) || (RoutingSettings?.IsDirty ?? false);

    /// <summary>
    /// Whether the footer Save/Cancel bar is shown: an import draft, or dirty open-list edits (only while this
    /// section is the one on screen).
    /// </summary>
    public bool ShowSaveBar => IsActiveSection && HasUnsavedChanges;

    /// <summary>
    /// Есть ли черновик или правки, для которых раздел держит полосу «Сохранить».
    /// </summary>
    public bool HasUnsavedChanges =>
        IsCreatingSectionRouting ? IsImportManual || IsImportDraft || IsImportCamera : IsEditDirty;

    /// <summary>
    /// Имя несохранённого списка.
    /// </summary>
    public string UnsavedName => RoutingEditor?.Name ?? string.Empty;

    /// <summary>
    /// Whether the footer Save button is shown: the import draft shows it with its editor; edits always.
    /// </summary>
    public bool ShowSaveButton => !IsCreatingSectionRouting || IsImportManual || IsImportDraft;

    /// <summary>
    /// Whether the footer Save button is enabled. A list this device cannot carry is not saved at all.
    /// </summary>
    public bool CanSave => !IsSaving
        && RoutingEditor is not { RouteBudgetExceeded: true }
        && (IsCreatingSectionRouting
            ? RoutingEditor is { IsNameMissing: false }
            : IsEditDirty);

    /// <summary>
    /// Whether the footer says the list turns into more routes than the device carries.
    /// </summary>
    public bool ShowRouteBudgetWarning => RoutingEditor is { RouteBudgetExceeded: true };

    /// <summary>
    /// The warning line above the footer buttons.
    /// </summary>
    public string RouteBudgetWarning => RoutingEditor is { RouteBudgetExceeded: true } editor
        ? Loc.Instance.Get("RoutingEditor_TooManyRoutes", editor.RouteCount, editor.RouteLimit)
        : string.Empty;

    private void RefreshEditBar()
    {
        OnPropertyChanged(nameof(IsEditDirty));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(ShowSaveButton));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(ShowRouteBudgetWarning));
        OnPropertyChanged(nameof(RouteBudgetWarning));
    }

    // Re-raise the computed section flags after an observable driver changes.
    private void RefreshSections()
    {
        OnPropertyChanged(nameof(IsSectionImport));
        OnPropertyChanged(nameof(IsSectionSettings));
        OnPropertyChanged(nameof(IsSectionExport));
        OnPropertyChanged(nameof(IsSectionAdvanced));
        OnPropertyChanged(nameof(ShowSettingsLoader));
        OnPropertyChanged(nameof(ShowSettingsEditor));
        OnPropertyChanged(nameof(ShowAdvancedEditor));
        OnPropertyChanged(nameof(ShowDeleteCard));
        OnPropertyChanged(nameof(ShowImportEditor));
        OnPropertyChanged(nameof(ShowImportCamera));
        OnPropertyChanged(nameof(IsImportManual));
        OnPropertyChanged(nameof(IsImportCamera));
        OnPropertyChanged(nameof(IsImportPresets));
        OnPropertyChanged(nameof(IsImportRegions));
        OnPropertyChanged(nameof(IsImportExternal));
        OnPropertyChanged(nameof(IsImportDraft));
        OnPropertyChanged(nameof(ShowImportMethods));
        OnPropertyChanged(nameof(ShowImportFrame));
        OnPropertyChanged(nameof(ShowListMode));
        RaiseListWarning();
        OnPropertyChanged(nameof(ShowListUpdate));
        OnPropertyChanged(nameof(ShowListReadOnly));
        OnPropertyChanged(nameof(ShowImportPresets));
        OnPropertyChanged(nameof(ShowImportRegions));
        OnPropertyChanged(nameof(ShowPresetLoader));
        OnPropertyChanged(nameof(CanExportOpenList));
        NotifyCatalogueChanged();
        RefreshEditBar();
    }

    // Re-raise the catalogue flags after a driver changes.
    private void NotifyCatalogueChanged()
    {
        OnPropertyChanged(nameof(IsSectionCatalogue));
        OnPropertyChanged(nameof(ShowCardStack));
        OnPropertyChanged(nameof(ShowCardGrid));
        OnPropertyChanged(nameof(ShowNoListsHint));
        NotifyHomeRouting();
    }

    private void OnEditScopeDirty(object? sender, EventArgs e) => RefreshEditBar();

    partial void OnIsCreatingSectionRoutingChanged(bool value) => RefreshSections();

    partial void OnManageSectionChanged(RoutingSection value) => RefreshSections();

    partial void OnSectionLoadingChanged(bool value) => RefreshSections();

    partial void OnImportMethodChanged(RoutingImportMethod value) => RefreshSections();

    partial void OnApplyingPresetChanged(bool value) => RefreshSections();

    partial void OnRegionSearchChanged(string value) => RebuildRegionCards();

    partial void OnHasRoutingListsChanged(bool value)
    {
        NotifyCatalogueChanged();
    }

    // Keeps the list that routes: the section lands on it next time, and turning routing off leaves it behind
    // instead of sending the section back to the top of the catalogue.
    partial void OnSelectedRoutingListIdChanged(long? value)
    {
        MarkSelectedList();
        if (value is not { } id || _prefs.LastRoutingList == id)
        {
            return;
        }

        _prefs.LastRoutingList = id;
        _prefs.Save();
    }

    /// <summary>
    /// The editor an existing list is opened in.
    /// </summary>
    protected virtual RoutingListEditorViewModel NewEditor(long id, string name, Action<long>? onSaved)
    {
        return new RoutingListEditorViewModel(_connection, id, name, onSaved);
    }

    /// <summary>
    /// The editor a list that does not exist yet is drafted in.
    /// </summary>
    protected virtual RoutingListEditorViewModel NewDraft(Action<long>? onSaved)
    {
        return new RoutingListEditorViewModel(_connection, onSaved);
    }

    /// <summary>
    /// Reconciles the routing-list catalogue from the snapshot.
    /// </summary>
    public virtual void Apply(StatusSnapshot snapshot)
    {
        _boundStatus = snapshot.BoundStatus;
        EnsureRegionDetected();

        // No catalogue in the snapshot means the agent has not read its store yet - keep what is on screen and
        // stay "not loaded", rather than reading it as an account with no lists.
        if (snapshot.RoutingLists is { } entries)
        {
            SyncRoutingLists(entries);
            HasRoutingLists = RoutingLists.Count > 0;
            MarkCatalogueKnown();
        }

        _serverListsOf = snapshot.ServerListsOf;
        var selected = snapshot.Configs.FirstOrDefault(entry => entry.Name == snapshot.SelectedTarget);
        _requiredRouting = selected?.Policy is not null && selected.LockedSettings.HasFlag(ProfileChoice.Routing)
            ? selected.UseRouting : null;
        _serverLists = snapshot.ServerLists ?? [];
        _foundApps = snapshot.FoundApps;
        RoutingEditor?.ApplyFoundApps(_foundApps);
        SelectedRoutingListId = snapshot.SelectedRoutingList;
        MarkSelectedList();
        _localDoh = snapshot.LocalDoh;
        _splitRouteLimit = snapshot.SplitRouteLimit;
        RoutingSettings?.ApplyRouteTtl(snapshot.RouteTtlSeconds);
        RoutingSettings?.ApplyLocalDoh(_localDoh);
        RoutingSettings?.ApplySplitRouteLimit(_splitRouteLimit);
        RoutingEditor?.ApplyRelayThreshold(_splitRouteLimit);
    }

    /// <summary>
    /// Whether the section waits for a catalogue the agent has not reported yet.
    /// </summary>
    public bool ShowCatalogueLoader => _enterDeferred;

    /// <summary>
    /// Whether the header says there are no saved lists; silent until the catalogue is known.
    /// </summary>
    public bool ShowNoListsHint => IsSectionCatalogue && _catalogueKnown && !HasRoutingLists;

    // The first snapshot settles the catalogue: an empty one now means there are no lists, and a section held
    // on its loader can finally land somewhere.
    private void MarkCatalogueKnown()
    {
        if (_catalogueKnown)
        {
            return;
        }

        _catalogueKnown = true;
        NotifyCatalogueChanged();
        if (!_enterDeferred)
        {
            return;
        }

        _enterDeferred = false;
        OnPropertyChanged(nameof(ShowCatalogueLoader));
        NotifyCatalogueChanged();
        if (IsActiveSection)
        {
            EnterSection();
        }
    }

    /// <summary>
    /// Идёт ли трафик по списку. Включение возвращает последний список, без списков ведёт на наборы.
    /// </summary>
    public bool HomeRoutingOn
    {
        get => _requiredRouting != false && SelectedRoutingListId is not null;
        set
        {
            if (value == HomeRoutingOn || HomeRoutingLocked)
            {
                return;
            }

            if (value && !HasRoutingLists)
            {
                _host.ShowRoutingPresets();
                OnPropertyChanged();
                return;
            }

            _ = AssignRoutingAsync(value ? PreferredDefaultList().Id : null);
        }
    }

    /// <summary>
    /// Стоит ли тумблер главного экрана на месте: сервер конфигурации разрешает только свои списки.
    /// </summary>
    public bool HomeRoutingLocked => _serverListsOf.Length > 0 || _requiredRouting == false
        || _requiredRouting == true && SelectedRoutingListId is not null;

    /// <summary>
    /// Подсказка тумблера главного экрана.
    /// </summary>
    public string HomeRoutingTip => _serverListsOf.Length > 0
        ? Loc.Instance.Get("Main_ServerListsOnlyOf", _serverListsOf)
        : HomeRoutingLocked ? Loc.Instance.Get("Transport_ManagedByServer")
        : Loc.Instance.Get("Main_HomeRoutingHint");

    /// <summary>
    /// Стоит ли тумблер открытого списка на месте.
    /// </summary>
    public bool OpenListLocked => EditRoutingList is { Locked: true };

    /// <summary>
    /// Почему тумблер открытого списка стоит на месте; пусто, пока он свободен.
    /// </summary>
    public string? OpenListLockTip => EditRoutingList is { Locked: true } open ? open.ActiveTip : null;

    /// <summary>
    /// Имя списка в строке главного экрана.
    /// </summary>
    public string HomeRoutingList => HasRoutingLists
        ? PreferredDefaultList().Name
        : Loc.Instance.Get("Main_HomeRoutingNone");

    /// <summary>
    /// Whether the open list is the one every config routes by.
    /// </summary>
    public bool IsOpenListActive => _requiredRouting != false && EditRoutingList is { } open && SelectedRoutingListId == open.Id;

    /// <summary>
    /// Whether every config routes by the open list. Setting it makes the open list the picked one, or leaves
    /// every config on its own settings.
    /// </summary>
    public bool UseOpenList
    {
        get => _openListEcho ?? IsOpenListActive;
        set
        {
            if (value == IsOpenListActive)
            {
                return;
            }

            if (OpenListLocked)
            {
                Dispatcher.UIThread.Post(() => TakeBackOpenList(value));
                return;
            }

            _ = AssignRoutingAsync(value && EditRoutingList is { } open ? open.Id : null);
        }
    }

    // Показывает нажатие и возвращает тумблер открытого списка на место.
    private void TakeBackOpenList(bool pressed)
    {
        _openListEcho = pressed;
        OnPropertyChanged(nameof(UseOpenList));
        _openListEcho = null;
        OnPropertyChanged(nameof(UseOpenList));
    }

    // Плашка обновления на карточке списка: агент берёт версию, которую отдал сервер.
    private async Task UpdateRoutingListAsync(RoutingListSummaryViewModel item)
    {
        try
        {
            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpUpdateRoutingList,
                [item.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
        }
    }

    /// <summary>
    /// Берёт новую версию открытого списка и перечитывает его правила и настройки.
    /// </summary>
    [RelayCommand]
    private async Task UpdateOpenListAsync()
    {
        if (EditRoutingList is not { HasUpdate: true } open)
        {
            return;
        }

        await UpdateRoutingListAsync(open);
        if (ReferenceEquals(EditRoutingList, open) && RoutingEditor is { IsNew: false } editor && RoutingSettings is { } settings)
        {
            await LoadSectionAsync(editor, settings);
        }
    }

    // Sends the assignment, then re-reads the switch from the state the agent answered with.
    private async Task AssignRoutingAsync(long? listId)
    {
        var id = listId is { } picked
            ? picked.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "none";
        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpAssignRouting, [id]));
        OnPropertyChanged(nameof(UseOpenList));
    }

    public void Reset()
    {
        _catalogueKnown = false;
        _enterDeferred = false;
        OnPropertyChanged(nameof(ShowCatalogueLoader));
        NotifyCatalogueChanged();
        RoutingLists.Clear();
        _shownEntries = new();
        HasRoutingLists = false;
        _requiredRouting = null;
        SelectedRoutingListId = null;
        RoutingEditor = null;
        RoutingSettings = null;
        EditRoutingList = null;
        _pendingEditRoutingListId = null;
        _listBeforeCreate = null;
        IsCreatingSectionRouting = false;
        ImportMethod = RoutingImportMethod.Picker;
        SectionScan = null;
        ManageSection = RoutingSection.Settings;
    }

    // Entering the routing section: keep an in-progress draft, land on the first list, or stand on the empty
    // catalogue, where «Добавить» offers the way in (mirrors the Config section).
    public void EnterSection()
    {
        if (IsCreatingSectionRouting)
        {
            return;
        }

        if (RoutingLists.Count == 0)
        {
            // The agent has not reported its lists yet: hold the section on a loader. Opening the import draft
            // here would stick, since a later catalogue never pulls the section back out of it (#134).
            if (!_catalogueKnown)
            {
                _enterDeferred = true;
                OnPropertyChanged(nameof(ShowCatalogueLoader));
                        NotifyCatalogueChanged();
            }

            return;
        }

        CloseOpenList();
    }

    // Возврат в каталог: открытый список закрывается вместе со своими редакторами.
    private void CloseOpenList()
    {
        ManageSection = RoutingSection.Settings;
        EditRoutingList = null;
        RoutingEditor = null;
        RoutingSettings = null;
        RefreshSections();
    }

    /// <summary>
    /// Открывает настройки списка, карточку которого нажали.
    /// </summary>
    [RelayCommand]
    private void OpenCard(RoutingListSummaryViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        ManageSection = RoutingSection.Settings;
        EditRoutingList = item;
    }

    /// <summary>
    /// Открывает «Дополнительно» списка, карточку которого нажали с плашки предупреждения UDP.
    /// </summary>
    [RelayCommand]
    private void OpenCardAdvanced(RoutingListSummaryViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        ManageSection = RoutingSection.Advanced;
        EditRoutingList = item;
    }

    /// <summary>
    /// Применяет список карточки или снимает применение, не открывая его настройки.
    /// </summary>
    [RelayCommand]
    private void SelectCard(RoutingListSummaryViewModel? item)
    {
        if (item is null || item.Locked)
        {
            return;
        }

        _ = AssignRoutingAsync(item.IsSelected ? null : item.Id);
    }

    /// <summary>
    /// Открывает раздел маршрутизации с главного экрана.
    /// </summary>
    [RelayCommand]
    private void OpenHomeRouting()
    {
        if (HasRoutingLists)
        {
            _host.ShowRouting();
            return;
        }

        _host.ShowRoutingPresets();
    }

    /// <summary>
    /// Отмечает в каталоге карточку, по которой кликнули или в которую вошли пультом.
    /// </summary>
    [RelayCommand]
    private void PickCard(RoutingListSummaryViewModel? item)
    {
        foreach (var row in RoutingLists)
        {
            row.IsPicked = ReferenceEquals(row, item);
        }
    }

    /// <summary>
    /// Двигает отмеченную карточку на шаг по каталогу и записывает порядок. Возвращает новое место
    /// или -1.
    /// </summary>
    public int MovePicked(int delta)
    {
        if (!IsSectionCatalogue || RoutingLists.FirstOrDefault(row => row.IsPicked) is not { } picked)
        {
            return -1;
        }

        var from = RoutingLists.IndexOf(picked);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= RoutingLists.Count)
        {
            return -1;
        }

        RoutingLists.Move(from, to);
        if (ApplyOrderCommand.CanExecute(null))
        {
            ApplyOrderCommand.Execute(null);
        }

        return to;
    }

    /// <summary>
    /// Хранит порядок, в котором драг оставил каталог списков.
    /// </summary>
    [RelayCommand]
    private async Task ApplyOrder()
    {
        var ids = RoutingLists.Select(list => list.Id).ToList();
        _pendingOrder = ids;
        var ack = await _connection.SendCommandAsync(new IpcCommand(
            IpcContract.OpReorderRoutingLists,
            [.. ids.Select(id => id.ToString(CultureInfo.InvariantCulture))]));
        if (!ack.Ok)
        {
            _pendingOrder = null;
            _host.Home.ShowNotice(IpcMessage.TryParse(ack.Message, out var key, out var args)
                ? Loc.Instance.Get(key, args)
                : ack.Message);
        }
    }

    // Ставит рамку на применённый список, пока в каталоге ничего не выбрано.
    private void EnsurePickedCard()
    {
        if (RoutingLists.Any(row => row.IsPicked))
        {
            return;
        }

        if (RoutingLists.FirstOrDefault(row => row.IsSelected) is { } used)
        {
            PickCard(used);
        }
    }

    // Отмечает в каталоге выбранный список и тот, по которому маршрутизация идёт на самом деле.
    private void MarkSelectedList()
    {
        var live = string.Equals(_boundStatus, ConnectionStatus.Connected, StringComparison.Ordinal);
        foreach (var row in RoutingLists)
        {
            row.IsSelected = SelectedRoutingListId is { } id && row.Id == id;
            row.PolicyLocked = _requiredRouting == false || _requiredRouting == true && row.IsSelected;
            row.IsLive = row.IsSelected && live && _requiredRouting != false;
            row.LockedBy = _serverListsOf.Length > 0 && (row.IsSelected || !_serverLists.Contains(row.Id)) ? _serverListsOf : string.Empty;
        }

        OnPropertyChanged(nameof(OpenListLocked));
        OnPropertyChanged(nameof(OpenListLockTip));
        EnsurePickedCard();
        NotifyHomeRouting();
    }

    // Строка маршрутизации на главном экране.
    private void NotifyHomeRouting()
    {
        OnPropertyChanged(nameof(HomeRoutingOn));
        OnPropertyChanged(nameof(HomeRoutingList));
        OnPropertyChanged(nameof(HomeRoutingLocked));
        OnPropertyChanged(nameof(HomeRoutingTip));
    }

    // Landing on the Routing section with nothing open: open the list that routes so it never opens empty, and
    // never on a list the user did not pick. A new-list draft in progress is left alone.
    public void SelectFirstIfNone()
    {
        if (EditRoutingList is null && RoutingEditor is not { IsNew: true } && RoutingLists.Count > 0)
        {
            EditRoutingList = PreferredDefaultList();
        }
    }

    // The list every config routes by, else the one that did last, else the first in the catalogue.
    private RoutingListSummaryViewModel PreferredDefaultList()
    {
        return CatalogueRow(SelectedRoutingListId) ?? CatalogueRow(_prefs.LastRoutingList) ?? RoutingLists[0];
    }

    // The catalogue row carrying this id, while it is still there.
    private RoutingListSummaryViewModel? CatalogueRow(long? id)
    {
        return id is > 0 ? RoutingLists.FirstOrDefault(r => r.Id == id) : null;
    }

    // Top menu: Settings / Import / Export. Import begins a fresh create draft; Settings / Export land on the
    // open list (or the first when none is open) and pick the sub-section.
    [RelayCommand]
    private void SelectRoutingSection(string target)
    {
        if (target == "import")
        {
            BeginManualImport();
            return;
        }

        LeaveImport();
        SelectFirstIfNone();
        ManageSection = target switch
        {
            "export" => RoutingSection.Export,
            "advanced" => RoutingSection.Advanced,
            _ => RoutingSection.Settings,
        };
        if (ManageSection == RoutingSection.Export)
        {
            RoutingEditor?.EnsureTransfer();
        }
    }

    /// <summary>
    /// Возвращает с экрана экспорта и из черновика импорта туда, откуда их открыли. Отдаёт, сделан ли шаг.
    /// </summary>
    public bool TryNavigateBack()
    {
        if (IsSectionImport && IsImportRegions)
        {
            ImportMethod = RoutingImportMethod.Presets;
            return true;
        }

        if (IsSectionExport || IsSectionAdvanced)
        {
            SelectRoutingSection("settings");
            return true;
        }

        if (!IsCreatingSectionRouting)
        {
            // Настройки списка возвращают в каталог, из которого их открыли.
            if (EditRoutingList is null)
            {
                return false;
            }

            CloseOpenList();
            return true;
        }

        AbandonCreate();
        return true;
    }

    // Discard an in-progress draft before switching to Settings / Export.
    private void LeaveImport()
    {
        if (IsCreatingSectionRouting)
        {
            AbandonCreate();
        }
    }

    // The Routing section's edit combo changed: build the rule editor and per-routing settings for the
    // selected list. A null pick is ignored (combo-rebuild artifact); the import path is a command.
    partial void OnEditRoutingListChanged(RoutingListSummaryViewModel? value)
    {
        // Switching (or clearing) the selected list disarms any pending delete confirmation (#143).
        RoutingDeletePending = false;
        RoutingDeleteStatus = string.Empty;
        RefreshSections();

        if (value is null)
        {
            return;
        }

        BuildSectionRoutingEditor(value.Id, value.Name, value.ReadOnly);
    }

    // Предупреждение открытого списка идёт за режимом и UDP его карточки.
    partial void OnEditRoutingListChanged(RoutingListSummaryViewModel? oldValue, RoutingListSummaryViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnOpenCardChanged;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnOpenCardChanged;
        }
    }

    private void OnOpenCardChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RoutingListSummaryViewModel.UseGlobalProxy) or nameof(RoutingListSummaryViewModel.AllUdp))
        {
            RaiseListWarning();
        }
    }

    // Что открытый список отдаёт туннелю сверх названного: черновик читается из своих настроек, сохранённый список
    // из своей карточки.
    private ListReach OpenListReach()
    {
        if (IsSectionImport)
        {
            return IsImportDraft && RoutingSettings is { } draft
                ? RoutingListSummaryViewModel.ReachOf(draft.UseGlobalProxy, draft.AllUdp)
                : ListReach.Named;
        }

        return EditRoutingList?.Reach ?? ListReach.Named;
    }

    /// <summary>
    /// Ставит или снимает предупреждения карточек и открытого списка по настройке окна.
    /// </summary>
    public void ApplyWarnings()
    {
        foreach (var card in RoutingLists)
        {
            card.Warn = _prefs.RoutingWarnings;
        }

        RaiseListWarning();
    }

    // Предупреждение открытого списка.
    private void RaiseListWarning()
    {
        OnPropertyChanged(nameof(ShowListWarning));
        OnPropertyChanged(nameof(ListWarningTitle));
        OnPropertyChanged(nameof(ListWarningText));
    }

    // The section rule-editor instance changed (new draft created, real list opened, or closed): re-mirror the
    // combo, subscribe the dirty signal, and re-hook the edit listeners that clear a stale "cannot delete" block.
    partial void OnRoutingEditorChanged(RoutingListEditorViewModel? oldValue, RoutingListEditorViewModel? newValue)
    {
        _rereadAfterLoad = false;
        newValue?.ApplyFoundApps(_foundApps);
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnEditPropertyChanged;
            oldValue.Rules.CollectionChanged -= OnEditCollectionChanged;
            oldValue.DirtyChanged -= OnEditScopeDirty;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnEditPropertyChanged;
            newValue.Rules.CollectionChanged += OnEditCollectionChanged;
            newValue.DirtyChanged += OnEditScopeDirty;
        }

        SyncTrafficFlags();
        RefreshSections();
    }

    // The per-routing settings editor changed: re-hook the edit listener and subscribe the dirty signal.
    partial void OnRoutingSettingsChanged(RoutingSettingsViewModel? oldValue, RoutingSettingsViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.PropertyChanged -= OnEditPropertyChanged;
            oldValue.DirtyChanged -= OnEditScopeDirty;
        }

        if (newValue is not null)
        {
            newValue.PropertyChanged += OnEditPropertyChanged;
            newValue.DirtyChanged += OnEditScopeDirty;
            newValue.ApplyLocalDoh(_localDoh);
            newValue.ApplySplitRouteLimit(_splitRouteLimit);
        }

        SyncTrafficFlags();
        OnPropertyChanged(nameof(ShowListMode));
        RaiseListWarning();
        RaiseAdvancedRows();
        RefreshEditBar();
    }

    // Строки экрана «Дополнительно» и подпись его кнопки идут за режимом списка и за порогом агента.
    private void RaiseAdvancedRows()
    {
        OnPropertyChanged(nameof(ShowAllUdp));
        OnPropertyChanged(nameof(ShowSplitRouteLimit));
        OnPropertyChanged(nameof(ShowUdpWithoutLimit));
    }

    // Any edit to the open list (a field or the rule set) clears a lingering delete line and refreshes the Save bar.
    private void OnEditPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        RoutingDeleteStatus = string.Empty;
        SyncTrafficFlags();
        if (ReferenceEquals(sender, RoutingSettings) && e.PropertyName == nameof(RoutingSettingsViewModel.UseGlobalProxy))
        {
            RaiseListWarning();
            RaiseAdvancedRows();
            if (IsCreatingSectionRouting)
            {
                RebuildTemplates();
                if (RoutingEditor is { GlobalProxyActive: false } draft)
                {
                    draft.SelectedRole = "proxy";
                }
            }
        }
        else if (ReferenceEquals(sender, RoutingSettings) && e.PropertyName == nameof(RoutingSettingsViewModel.AllUdp))
        {
            RaiseListWarning();
        }
        else if (ReferenceEquals(sender, RoutingSettings) && e.PropertyName == nameof(RoutingSettingsViewModel.ShowSplitRouteLimit))
        {
            RaiseAdvancedRows();
        }

        RefreshEditBar();
    }

    // Feeds the traffic card's flags into the rule editor: the full tunnel closes the Proxy bucket, and both
    // flags travel with the exported payload.
    private void SyncTrafficFlags()
    {
        if (RoutingEditor is { } editor)
        {
            editor.GlobalProxyActive = RoutingSettings?.UseGlobalProxy ?? false;
            editor.AllUdpActive = RoutingSettings?.AllUdp ?? false;
        }
    }

    private void OnEditCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        RoutingDeleteStatus = string.Empty;
        RefreshEditBar();
    }

    // Builds the Routing section's rule editor + per-routing settings for a real (saved) list. Independent of
    // the selection - the section catalogue is standalone.
    private void BuildSectionRoutingEditor(long id, string name, bool readOnly)
    {
        if (RoutingEditor is not null && RoutingEditor.Id == id && !RoutingEditor.IsNew)
        {
            return;
        }

        var editor = NewEditor(id, name, OnSectionRoutingEditorSaved);
        editor.IsReadOnly = readOnly;
        RoutingEditor = editor;

        var settings = new RoutingSettingsViewModel(_connection, id) { ReadOnly = readOnly };
        RoutingSettings = settings;

        _ = LoadSectionAsync(editor, settings);
    }

    // Holds the section loader until the opened list's rules and traffic settings both finish, then reveals the
    // editor fully populated so nothing reflows (#193). A superseding open leaves the stale load's clear to the
    // newer one (the editor instance no longer matches).
    private async Task LoadSectionAsync(RoutingListEditorViewModel editor, RoutingSettingsViewModel settings)
    {
        SectionLoading = true;
        try
        {
            await Task.WhenAll(editor.LoadAsync(), settings.LoadAsync());
        }
        finally
        {
            if (ReferenceEquals(RoutingEditor, editor))
            {
                SectionLoading = false;
                if (_rereadAfterLoad)
                {
                    _rereadAfterLoad = false;
                    RereadOpenList();
                }
            }
        }
    }

    // When the Routing section's new (id=0) list is first saved it gets a real id: retarget its per-routing
    // settings and pin the selection to the freshly-created list. The list's summary row is not in
    // RoutingLists yet (it arrives on the next snapshot), so remember the id and let SyncRoutingLists select
    // it once present; if it is already there, select it now.
    private void OnSectionRoutingEditorSaved(long id)
    {
        if (RoutingSettings is { } draft)
        {
            draft.Retarget(id);
        }
        else
        {
            var settings = new RoutingSettingsViewModel(_connection, id);
            RoutingSettings = settings;
            _ = settings.LoadAsync();
        }

        var created = RoutingLists.FirstOrDefault(r => r.Id == id);
        if (created is not null)
        {
            _pendingEditRoutingListId = null;
            EditRoutingList = created;
        }
        else
        {
            _pendingEditRoutingListId = id;
        }
    }

    private void SyncRoutingLists(IReadOnlyList<RoutingListEntry> entries)
    {
        // Reconcile in place (match by id) so the selected-list highlight is not dropped and re-set on every
        // snapshot.
        // A drag just sent its order: leave the rows where the user put them until the agent's snapshot carries
        // that order back, so a snapshot already on its way does not throw them about meanwhile.
        var holdOrder = _pendingOrder is { } pending
            && !pending.SequenceEqual(entries.Select(e => e.Id));
        if (!holdOrder)
        {
            _pendingOrder = null;
        }

        var present = entries.Select(e => e.Id).ToHashSet();
        holdOrder |= ListReorder<RoutingListSummaryViewModel>.IsPreviewing(RoutingLists)
            && present.Count == RoutingLists.Count && RoutingLists.All(row => present.Contains(row.Id));
        for (var i = RoutingLists.Count - 1; i >= 0; i--)
        {
            if (!present.Contains(RoutingLists[i].Id))
            {
                RoutingLists.RemoveAt(i);
            }
        }

        var reread = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var existing = RoutingLists.FirstOrDefault(r => r.Id == entry.Id);

            // Открытый список «Только чтение» сменил версию у агента: редактор его перечитывает.
            reread |= entry.ReadOnly && existing is not null && ReferenceEquals(existing, EditRoutingList)
                && _shownEntries.TryGetValue(entry.Id, out var seen) && seen != entry;
            if (existing is null)
            {
                existing = new RoutingListSummaryViewModel
                {
                    Id = entry.Id,
                    Warn = _prefs.RoutingWarnings,
                    Open = OpenCard,
                    OpenAdvanced = OpenCardAdvanced,
                    TakeUpdate = UpdateRoutingListAsync,
                };
                RoutingLists.Insert(Math.Min(i, RoutingLists.Count), existing);
            }
            else
            {
                var from = RoutingLists.IndexOf(existing);
                if (from != i && !holdOrder)
                {
                    RoutingLists.Move(from, i);
                }
            }

            existing.Name = entry.Name;
            existing.RuleCount = entry.RuleCount;
            existing.RouteCount = entry.RouteCount;
            existing.DomainCount = entry.DomainCount;
            existing.ProxyRuleCount = entry.ProxyRuleCount;
            existing.DirectRuleCount = entry.DirectRuleCount;
            existing.BlockRuleCount = entry.BlockRuleCount;
            existing.UseGlobalProxy = entry.UseGlobalProxy;
            existing.AllUdp = entry.AllUdp;
            existing.Source = entry.Source;
            existing.HasUpdate = entry.HasUpdate;
            existing.ReadOnly = entry.ReadOnly;
        }

        _shownEntries = entries.ToDictionary(entry => entry.Id);

        // Reconcile the selected list: if removed elsewhere drop the editor; if its instance was replaced by a
        // fresh row of the same id, re-point at the surviving instance so the combo stays selected. A pending
        // new-list draft (RoutingEditor.IsNew) is left alone.
        if (EditRoutingList is not null && !RoutingLists.Contains(EditRoutingList))
        {
            var same = RoutingLists.FirstOrDefault(r => r.Id == EditRoutingList.Id);
            if (same is not null)
            {
                EditRoutingList = same;
            }
            else if (RoutingEditor is not { IsNew: true })
            {
                EditRoutingList = null;
                RoutingEditor = null;
                RoutingSettings = null;
            }
        }

        // A list just created here: once its summary row arrives, select it so the combo shows it and «Удалить»
        // becomes available. The editor already cleared IsNew on its first save, so selecting it short-circuits
        // BuildSectionRoutingEditor (no rebuild, no re-fetch, no lost edits).
        if (_pendingEditRoutingListId is long pendingId)
        {
            var row = RoutingLists.FirstOrDefault(r => r.Id == pendingId);
            if (row is not null)
            {
                _pendingEditRoutingListId = null;
                EditRoutingList = row;
            }
        }

        // Открытый список изменился вне редактора: редактор берёт новое имя и флаг «Только чтение».
        if (EditRoutingList is { } open && RoutingEditor is { } editor && editor.Id == open.Id)
        {
            editor.TakeName(open.Name);
            ShowReadOnly(open, editor, reread);
        }

        RaiseListWarning();
        OnPropertyChanged(nameof(ShowListUpdate));
        OnPropertyChanged(nameof(ShowListReadOnly));
        OnPropertyChanged(nameof(ShowDeleteCard));
        OnPropertyChanged(nameof(DeleteListPrompt));
        MarkSelectedList();
    }

    // Ставит флаг «Только чтение» на редактор и настройки открытого списка; версию, легшую без владельца, они
    // перечитывают.
    private void ShowReadOnly(RoutingListSummaryViewModel open, RoutingListEditorViewModel editor, bool reread)
    {
        editor.IsReadOnly = open.ReadOnly;
        if (open.ReadOnly)
        {
            RoutingDeletePending = false;
        }

        if (RoutingSettings is { } settings)
        {
            settings.ReadOnly = open.ReadOnly;
        }

        if (reread)
        {
            RereadOpenList();
        }
    }

    // Перечитывает открытый список, бросив набранное; идущая загрузка перечитывает его, когда закончится.
    private void RereadOpenList()
    {
        if (EditRoutingList is not { } open || RoutingEditor is not { } editor || editor.Id != open.Id
            || RoutingSettings is not { } settings)
        {
            return;
        }

        if (SectionLoading)
        {
            _rereadAfterLoad = true;
            return;
        }

        editor.Revert();
        settings.Revert();
        editor.TakeName(open.Name);
        _ = LoadSectionAsync(editor, settings);
    }

    // ---- Import create-form: "+ Импорт" opens a new-list draft with a method picker (blank / file / paste / QR). ----

    // "Импорт": show a fresh create-editor with the SAME form as an existing list - rules AND the per-routing
    // traffic settings - just with empty fields, so everything can be set up before the first save (#5). The
    // draft settings target id 0 until the list is created, then get retargeted at the real id.
    private void BeginSectionRouting()
    {
        // Remember the open list so Cancel restores it (or «- не выбрано -»).
        _listBeforeCreate = EditRoutingList;

        // A new draft has no server data to load: show its empty form at once, never the section loader (#193).
        SectionLoading = false;

        // The draft stands on a clear slate: the open list is dropped before its editor is built.
        RoutingSettings = null;
        EditRoutingList = null;
        var editor = NewDraft(OnSectionRoutingEditorSaved);
        RoutingEditor = editor;
        _ = editor.LoadAsync();

        // Draft traffic settings (id 0, no load - a new list has none server-side). Committed once the list is
        // created and retargeted at the real id (#5).
        RoutingSettings = new RoutingSettingsViewModel(_connection, 0);
        SelectedTemplate = null;
        RebuildTemplates();

        ImportMethod = RoutingImportMethod.Picker;
        SectionScan = null;
        _assignAfterSave = false;
        IsCreatingSectionRouting = true;
    }

    // Открывает черновик, если он ещё не начат.
    private void EnsureSectionRouting()
    {
        if (!IsCreatingSectionRouting)
        {
            BeginSectionRouting();
        }
    }

    /// <summary>
    /// Открывает черновик под разобранный файл, буфер обмена или снимок.
    /// </summary>
    public void BeginImportDraft()
    {
        EnsureSectionRouting();
        ImportMethod = RoutingImportMethod.Draft;
    }

    // Ссылка «Источники geo» над записями: гео-базы правятся оттуда, куда их подставляют.
    [RelayCommand]
    private void OpenGeoSources()
    {
        _host.ShowGeoSources();
    }

    // Шаблон «Вручную».
    private void BeginManualImport()
    {
        EnsureSectionRouting();
        PickTemplate(RoutingImportMethod.Manual);
    }

    // Открывает создание списка из набора.
    [RelayCommand]
    private void BeginAddList()
    {
        BeginPresetImport();
    }

    // Шаблон готового набора.
    private void BeginPresetImport()
    {
        EnsureSectionRouting();
        PickTemplate(RoutingImportMethod.Presets);
    }

    // Открывает форму выбранного способа.
    private void PickTemplate(RoutingImportMethod method)
    {
        if (SelectedTemplate?.Method != method)
        {
            SelectedTemplate = DefaultTemplate(method) ?? SelectedTemplate;
        }

        ImportMethod = method;
    }

    private RoutingTemplateItemViewModel? DefaultTemplate(RoutingImportMethod method)
    {
        if (method == RoutingImportMethod.Presets)
        {
            var android = OperatingSystem.IsAndroid();
            return RoutingPresets.DefaultFor(Templates, android);
        }

        return Templates.FirstOrDefault(row => row.Method == method);
    }

    // Выбранная строка открывает форму своего способа.
    partial void OnSelectedTemplateChanged(RoutingTemplateItemViewModel? value)
    {
        if (value is null || _fillingTemplates || !IsCreatingSectionRouting)
        {
            return;
        }

        ImportMethod = value.Method;
    }

    /// <summary>
    /// Открывает экран готовых наборов.
    /// </summary>
    public void EnterPresets()
    {
        BeginPresetImport();
    }

    // Собирает шаблоны под режим черновика: наборы режима, свои правила, импорт; выбор остаётся на той же строке.
    private void RebuildTemplates()
    {
        var full = RoutingSettings?.UseGlobalProxy ?? false;
        var picked = SelectedTemplate;
        _fillingTemplates = true;
        try
        {
            Templates.Clear();
            foreach (var preset in RoutingPresets.Of(full))
            {
                Templates.Add(new RoutingTemplateItemViewModel(preset));
            }

            Templates.Add(new RoutingTemplateItemViewModel(RoutingImportMethod.Manual));
            Templates.Add(new RoutingTemplateItemViewModel(RoutingImportMethod.External));
            SelectedTemplate = Templates.FirstOrDefault(row => row.Matches(picked))
                ?? DefaultTemplate(RoutingImportMethod.Presets);
        }
        finally
        {
            _fillingTemplates = false;
        }
    }

    // Экран выбора региона: список geoip из гео-баз с поиском.
    [RelayCommand]
    private void OpenRegions()
    {
        EnsureSectionRouting();
        RegionSearch = string.Empty;
        ImportMethod = RoutingImportMethod.Regions;
        _ = LoadRegionsAsync();
    }

    private async Task LoadRegionsAsync()
    {
        if (_geoRegions.Count > 0)
        {
            RebuildRegionCards();
            return;
        }

        RegionsLoading = true;
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpListGeo, []));
            if (ack.Ok)
            {
                _geoRegions.AddRange(ack.Message
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(token => token.StartsWith(GeoIpPrefix, StringComparison.OrdinalIgnoreCase))
                    .Select(token => token[GeoIpPrefix.Length..].ToLowerInvariant())
                    .Distinct(StringComparer.Ordinal));
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or TimeoutException)
        {
        }
        finally
        {
            RegionsLoading = false;
            RebuildRegionCards();
        }
    }

    // Список регионов: сверху отмеченные, следом найденные поиском.
    private void RebuildRegionCards()
    {
        RegionCards.Clear();
        var search = RegionSearch.Trim();
        var matched = _geoRegions
            .Where(code => !_presetRegions.Contains(code, StringComparer.Ordinal))
            .Where(code => RegionMatches(code, search))
            .OrderBy(RoutingPresets.RegionName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var code in _presetRegions)
        {
            RegionCards.Add(new RegionItemViewModel(code, true, OnRegionToggled));
        }

        foreach (var code in matched.Take(RegionLimit))
        {
            RegionCards.Add(new RegionItemViewModel(code, false, OnRegionToggled));
        }

        RegionsTrimmed = matched.Count > RegionLimit
            ? Loc.Instance.Get("Preset_RegionMore", matched.Count - RegionLimit)
            : string.Empty;
    }

    private static bool RegionMatches(string code, string search) => search.Length == 0
        || code.Contains(search, StringComparison.OrdinalIgnoreCase)
        || RoutingPresets.RegionName(code).Contains(search, StringComparison.OrdinalIgnoreCase)
        || RoutingPresets.RegionNativeName(code).Contains(search, StringComparison.CurrentCultureIgnoreCase);

    // Отметка региона: по выбранным разворачиваются правила наборов.
    private void OnRegionToggled(RegionItemViewModel item)
    {
        if (item.IsPicked)
        {
            if (!_presetRegions.Contains(item.Code, StringComparer.Ordinal))
            {
                _presetRegions.Add(item.Code);
            }
        }
        else
        {
            _presetRegions.Remove(item.Code);
        }

        _prefs.PresetRegions = string.Join(',', _presetRegions);
        _prefs.Save();
        OnPropertyChanged(nameof(PresetRegionsLabel));
    }

    /// <summary>
    /// Заполняет черновик набором и открывает редактор.
    /// </summary>
    [RelayCommand]
    private async Task ApplyPreset(RoutingTemplateItemViewModel? item)
    {
        await ApplyPresetAsync(item, false);
    }

    // Набор ложится в черновик; посев первого запуска сохраняет его сам.
    private async Task ApplyPresetAsync(RoutingTemplateItemViewModel? item, bool commit)
    {
        if (item?.Preset is not { } preset || RoutingEditor is not { } editor)
        {
            return;
        }

        if (preset.NeedsCountry && _presetRegions.Count == 0)
        {
            OpenRegions();
            return;
        }

        ApplyingPreset = true;
        try
        {
            editor.Name = UniqueName.Resolve(item.Name, RoutingLists.Select(row => row.Name));
            FillBucket(editor.ProxyRules, RoutingPresets.Rules(preset.Proxy, _presetRegions));
            FillBucket(editor.DirectRules, RoutingPresets.Rules(preset.Direct, _presetRegions));

            if (preset.LocalSubnets)
            {
                // Подсети ложатся в корзину «Напрямую», а не в открытую по умолчанию «Через VPN».
                editor.SelectedRole = "direct";
                await editor.AddLocalSubnetsCommand.ExecuteAsync(null);
            }

            if (RoutingSettings is { } settings)
            {
                settings.UseGlobalProxy = preset.UseGlobalProxy;
                settings.AllUdp = preset.AllUdp;
            }

            _assignAfterSave = true;
            if (!commit)
            {
                ImportMethod = RoutingImportMethod.Draft;
                return;
            }

            await SaveNewList();
            if (editor.IsNew)
            {
                return;
            }

            // Строка созданного списка ещё едет снимком: без сброса ожидания она откроет редактор поверх каталога.
            _pendingEditRoutingListId = null;
            EditRoutingList = null;
        }
        finally
        {
            ApplyingPreset = false;
        }
    }

    private static void FillBucket(ObservableCollection<string> bucket, IReadOnlyList<string> rules)
    {
        bucket.Clear();
        foreach (var rule in rules)
        {
            bucket.Add(rule);
        }
    }

    // Способ «Сканировать QR-код».
    [RelayCommand]
    private void BeginCameraImport()
    {
        if (!QrCameraScannerHost.IsAvailable)
        {
            return;
        }

        EnsureSectionRouting();
        SectionScan = new ScanViewModel(TryAcceptScannedRouting);
        ImportMethod = RoutingImportMethod.Camera;
    }

    // Applies an imported blob (from file / clipboard / QR) into the draft editor and reveals it for review.
    public void ApplyImportText(string text)
    {
        if (RoutingEditor is not { } editor)
        {
            return;
        }

        if (editor.ApplyImport(text, out var options))
        {
            if (options is not null && RoutingSettings is { } settings)
            {
                settings.AllUdp = options.AllUdp;
                settings.UseGlobalProxy = options.UseGlobalProxy;
            }
        }

        SectionScan = null;
        ImportMethod = RoutingImportMethod.Draft;
    }

    /// <summary>
    /// Импортирует брошенный драгом список маршрутизации: сохраняет под его именем и выбирает.
    /// </summary>
    public async Task<bool> ImportDroppedListAsync(string text)
    {
        if (!PortableTransfer.TryDecodeRouting(text, out var importedName, out _))
        {
            return false;
        }

        var editor = NewDraft(null);
        editor.ApplyImport(text, out var options);
        editor.Name = string.IsNullOrWhiteSpace(importedName)
            ? Loc.Instance.Get("MainVm_NewListDefaultName")
            : importedName;

        if (!await editor.SaveAsync())
        {
            return false;
        }

        if (options is not null)
        {
            var settings = new RoutingSettingsViewModel(_connection, editor.Id)
            {
                AllUdp = options.AllUdp,
                UseGlobalProxy = options.UseGlobalProxy,
            };
            await settings.CommitAsync();
        }

        if (!IsCreatingSectionRouting && !IsEditDirty)
        {
            var row = RoutingLists.FirstOrDefault(r => r.Id == editor.Id);
            if (row is not null)
            {
                _pendingEditRoutingListId = null;
                EditRoutingList = row;
            }
            else
            {
                _pendingEditRoutingListId = editor.Id;
            }
        }

        return true;
    }

    /// <summary>
    /// Импорт брошенных драгом файлов: в каталог берутся только списки маршрутизации.
    /// </summary>
    [RelayCommand]
    private async Task DropFiles(IReadOnlyList<string>? paths)
    {
        if (paths is null || paths.Count == 0)
        {
            return;
        }

        var imported = 0;
        var bundle = 0;
        var rejected = 0;

        foreach (var path in paths)
        {
            var item = await ImportDispatcher.ClassifyFileAsync(path);
            if (item.Kind == DroppedKind.Bundle)
            {
                bundle++;
            }
            else if (item.Kind == DroppedKind.RoutingList && await ImportDroppedListAsync(item.RoutingText!))
            {
                imported++;
            }
            else
            {
                rejected++;
            }
        }

        _host.Home.ShowNotice(ImportDispatcher.Notice(imported, "Drop_ImportedRouting", bundle, rejected));
    }

    // The scanner reports a decoded QR's raw text; accept it only when it decodes to a routing list.
    private bool TryAcceptScannedRouting(string text)
    {
        if (!PortableTransfer.TryDecodeRouting(text, out _, out _))
        {
            return false;
        }

        ApplyImportText(text);
        return true;
    }

    // Footer Save/Cancel: the same bar serves the import draft and the open-list edits.
    [RelayCommand]
    private async Task SaveSection()
    {
        _host.ArmReconnectPrompt();
        IsSaving = true;
        try
        {
            if (IsCreatingSectionRouting)
            {
                await SaveNewList();
            }
            else
            {
                await SaveRoutingEdit();
            }
        }
        finally
        {
            IsSaving = false;
        }
    }

    // Footer Cancel: an import draft returns to the method picker in place (discards the drafted rules, no
    // navigation); an open-list edit reverts to its baseline. Leaving the import section fully is the top tabs.
    [RelayCommand]
    private void CancelSection()
    {
        if (IsCreatingSectionRouting)
        {
            AbandonCreate();
        }
        else
        {
            CancelRoutingEdit();
        }
    }

    // Footer Save (open list): commit the dirty rules and traffic settings atomically. A rejected step surfaces
    // its own reason and leaves the rest pending.
    private async Task SaveRoutingEdit()
    {
        if (RoutingEditor is { IsDirty: true } editor)
        {
            if (!await editor.CommitAsync())
            {
                RefreshEditBar();
                return;
            }

            editor.CaptureBaseline();
        }

        if (RoutingSettings is { IsDirty: true } settings)
        {
            if (!await settings.CommitAsync())
            {
                RefreshEditBar();
                return;
            }

            settings.CaptureBaseline();
        }

        RefreshEditBar();
    }

    // Footer Cancel (open list): revert the rules and traffic settings to their loaded baseline.
    private void CancelRoutingEdit()
    {
        RoutingEditor?.Revert();
        RoutingSettings?.Revert();
        RefreshEditBar();
    }

    // Footer Save (import draft): create the list, then commit its traffic settings against the new id.
    private async Task SaveNewList()
    {
        if (RoutingEditor is null)
        {
            return;
        }

        // CommitAsync validates the name, then on a new list adopts the real id, clears IsNew,
        // and calls OnSectionRoutingEditorSaved (retargets the draft settings, selects the created list).
        if (!await RoutingEditor.CommitAsync())
        {
            RefreshEditBar();
            return;
        }

        RoutingEditor.CaptureBaseline();

        if (RoutingSettings is { IsDirty: true } settings)
        {
            if (await settings.CommitAsync())
            {
                settings.CaptureBaseline();
            }
        }

        if (_assignAfterSave)
        {
            _assignAfterSave = false;
            await AssignRoutingAsync(RoutingEditor.Id);
        }

        IsCreatingSectionRouting = false;
        ImportMethod = RoutingImportMethod.Picker;
        SectionScan = null;
        _listBeforeCreate = null;
        ManageSection = RoutingSection.Settings;
        RefreshSections();
    }

    // Footer Cancel (import draft): discard the draft and restore the list open before "+ Импорт".
    private void CancelNewList()
    {
        IsCreatingSectionRouting = false;
        ImportMethod = RoutingImportMethod.Picker;
        SectionScan = null;
        _assignAfterSave = false;
        RoutingEditor = null;
        RoutingSettings = null;
        ManageSection = RoutingSection.Settings;
        EditRoutingList = _listBeforeCreate;
        _listBeforeCreate = null;
    }

    /// <summary>
    /// Drops the geo entries fetched into the open editor when the section is left.
    /// </summary>
    public void LeaveSection()
    {
        RoutingEditor?.ClearRuleDetails();
    }

    // Discard the import draft when the routing section is left for another one.
    public void AbandonCreate()
    {
        if (IsCreatingSectionRouting)
        {
            CancelNewList();
        }
    }

    // The routing-list Delete trigger (#143): a new unsaved draft is not offered here (hidden while IsNew).
    // Otherwise arm the inline confirm/cancel pair (#4).
    [RelayCommand]
    private void RequestDeleteSectionRoutingList()
    {
        if (RoutingEditor is null || RoutingEditor.IsNew)
        {
            return;
        }

        RoutingDeleteStatus = string.Empty;
        RoutingDeletePending = true;
    }

    // Inline Cancel: disarm the routing-list delete confirm.
    [RelayCommand]
    private void CancelDeleteRouting()
    {
        RoutingDeletePending = false;
        RoutingDeleteStatus = string.Empty;
    }

    // Inline Confirm: удаляет список и возвращает в каталог.
    [RelayCommand]
    private async Task ConfirmDeleteSectionRoutingList()
    {
        RoutingDeletePending = false;
        if (RoutingEditor is null)
        {
            return;
        }

        var deletedId = RoutingEditor.Id;

        // Применённый список удаляется как любой другой: правила переходят на первый оставшийся, а без него снимаются.
        if (SelectedRoutingListId == deletedId)
        {
            await AssignRoutingAsync(RoutingLists.FirstOrDefault(r => r.Id != deletedId)?.Id);
        }

        if (!await RoutingEditor.DeleteAsync())
        {
            RoutingDeleteStatus = RoutingEditor.StatusMessage;
            return;
        }

        CloseOpenList();
    }
}

/// <summary>
/// Routing screen manage sub-section.
/// </summary>
internal enum RoutingSection
{
    Settings,
    Export,
    Advanced,
}

/// <summary>
/// Routing import create-form method.
/// </summary>
internal enum RoutingImportMethod
{
    Picker,
    Presets,
    Regions,
    Manual,
    External,
    Draft,
    Camera,
}
