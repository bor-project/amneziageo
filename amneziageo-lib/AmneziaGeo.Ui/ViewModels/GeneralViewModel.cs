using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// General screen: theme and language preferences, version/about, and the app self-update flow.
/// </summary>
internal sealed partial class GeneralViewModel : ViewModelBase
{
    private MainWindowViewModel? _host;
    private bool _tunnelActive;
    private readonly IAgentConnection _connection;
    private readonly UiPreferences _prefs;

    private UpdateOffer _offer = UpdateOffer.None;
    private static readonly TimeSpan UpdateStateTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan UpdateTransferTimeout = TimeSpan.FromSeconds(30);
    private event Action? UpdateStateChanged;
    private bool _hasUpdateSnapshot;
    private long? _updateCheckCompleted;
    private long _updateConnectionRevision;
    private string? _bannerUpdateVersion;
    private string? _downloadedSetupPath;
    private string? _downloadedVersion;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _upToDateCts;

    // The report of the download progress on its way to the agent and the percent it carries.
    private Task _progressReport = Task.CompletedTask;
    private int _reportedPercent;
    private DispatcherTimer? _autoUpdateTimer;
    private bool _autoChecksStarted;
    private bool _autoCheckArmed;

    // Проверки обновлений, отложенные до принятия условий.
    private bool _autoChecksWanted;

    // The Linux and Android agents own the update: they download the package and hand it to the installer, so the
    // window only relays the commands and mirrors the state the snapshot carries.
    private readonly bool _agentUpdates = OperatingSystem.IsLinux() || OperatingSystem.IsAndroid();
    private string _agentPhase = string.Empty;
    private string? _installingVersion;

    // Tracks an installation request from this window.
    private bool _applying;
    private bool _manualChecking;
    private bool _agentChecking;
    private bool _agentUpdateBusy;

    // Set by the host to run the byte-pump under the process-alive pin, so closing a window mid-download neither
    // quits the app nor aborts the download (#21). Falls back to a direct download when unset.
    private Action? _pinnedDownloadRunner;

    // Set while OnCultureChanged re-localizes the combos; suppresses their change handlers.
    private bool _syncingCombos;

    // Set while a combo restore is queued.
    private bool _restoringCombos;

    // Set while Apply seeds the update settings from the snapshot; suppresses their autosave push.
    private bool _suppressSettingPush;

    // Narrow-window layout flag, pushed by the shell.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRepairDivider))]
    private bool _isCompact;

    partial void OnIsCompactChanged(bool value)
    {
        if (BundleExport is { } export)
        {
            export.IsCompact = value;
        }
    }

    /// <summary>
    /// UI language options.
    /// </summary>
    public ObservableCollection<string> Languages { get; } = [Loc.Instance.Get("Lang_System"), "Русский", "English"];

    [ObservableProperty]
    private int _selectedLanguageIndex;

    /// <summary>
    /// UI theme options.
    /// </summary>
    public ObservableCollection<string> Themes { get; } = [Loc.Instance.Get("Theme_System"), Loc.Instance.Get("Theme_Light"), Loc.Instance.Get("Theme_Dark")];

    [ObservableProperty]
    private int _selectedThemeIndex;

    [ObservableProperty]
    private bool _routingWarnings;

    [ObservableProperty]
    private bool _showHomeRouting;

    [ObservableProperty]
    private bool _showHomeProxy;

    [ObservableProperty]
    private string _appVersion = "AmneziaGeo -";

    [ObservableProperty]
    private string _vpnEngines = "AmneziaWG";

    // Raw engine version from the snapshot; empty renders the localized placeholder live on a language change.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AmneziaVersion))]
    private string _engineVersion = string.Empty;

    // Baked build target (win-<arch>[-fdd]); empty on a build with none (dev / non-Windows), hiding the row.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BuildType))]
    [NotifyPropertyChangedFor(nameof(HasBuildType))]
    private string _buildTarget = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUpdateUrl))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    private string _updateUrl = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckUpdateText))]
    private bool _updateAvailable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CheckUpdateText))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    private bool _updateChecking;

    [ObservableProperty]
    private bool _updateCheckFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateVersionBadgeText))]
    [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
    private string _updateVersion = string.Empty;

    [ObservableProperty]
    private string _updateDescription = string.Empty;

    [ObservableProperty]
    private string _updateStatus = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(DownloadActive))]
    private bool _updateDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(DownloadActive))]
    [NotifyPropertyChangedFor(nameof(UpdateBannerVisible))]
    [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
    private bool _updateDownloaded;

    // The system installer holds the package: the download step is over and must not be offered again.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowDownloadButton))]
    [NotifyPropertyChangedFor(nameof(CanCheckUpdate))]
    [NotifyPropertyChangedFor(nameof(CanDownloadUpdate))]
    [NotifyPropertyChangedFor(nameof(CanInstallUpdate))]
    [NotifyCanExecuteChangedFor(nameof(CheckUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(DownloadUpdateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyUpdateCommand))]
    [NotifyPropertyChangedFor(nameof(UpdateBannerText))]
    private bool _updateInstalling;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DownloadActive))]
    private int _updateDownloadPercent;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateBannerVisible))]
    private bool _updateOfferBannerVisible;

    // Selective bundle export/import shown inline instead of a modal dialog; back returns to the general page.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsGeneralMain))]
    [NotifyPropertyChangedFor(nameof(IsBundleExport))]
    [NotifyPropertyChangedFor(nameof(IsBundleImport))]
    private BundleMode _bundleMode;

    [ObservableProperty]
    private BundleExportViewModel? _bundleExport;

    [ObservableProperty]
    private BundleImportViewModel? _bundleImport;

    /// <summary>
    /// The channel the update check reads, in the order of <see cref="Channels"/>.
    /// </summary>
    [ObservableProperty]
    private int _selectedChannelIndex;

    /// <summary>
    /// The channels the build offers, in the order they widen.
    /// </summary>
    public ObservableCollection<string> Channels { get; } = [.. UpdateChannels.All.Select(ChannelLabel)];

    /// <summary>
    /// Блок «Работа в фоне».
    /// </summary>
    public BackgroundLimitsViewModel Background { get; }

    /// <summary>
    /// Выбор уведомления туннеля; есть только на телефоне Android.
    /// </summary>
    public TunnelNoticeChoice? NoticeChoice { get; }

    /// <summary>
    /// Whether the network-repair action is offered (Windows only).
    /// </summary>
    public bool CanRepairNetwork => OperatingSystem.IsWindows();

    /// <summary>
    /// Ставит разделитель перед карточкой починки сети.
    /// </summary>
    public bool ShowRepairDivider => IsCompact && CanRepairNetwork;

    /// <summary>
    /// Transient result line for the network-repair action.
    /// </summary>
    [ObservableProperty]
    private string _networkRepairStatus = string.Empty;

    /// <summary>
    /// ctor
    /// </summary>
    public GeneralViewModel(IAgentConnection connection, UiPreferences prefs)
    {
        _connection = connection;
        _prefs = prefs;
        // Seed backing fields from prefs without echoing OnChanged.
        _selectedThemeIndex = IndexForTheme(prefs.Theme);
        _selectedLanguageIndex = IndexForLanguage(prefs.Language);
        _routingWarnings = prefs.RoutingWarnings;
        _showHomeRouting = prefs.ShowHomeRouting;
        _showHomeProxy = prefs.ShowHomeProxy;
        NoticeChoice = OperatingSystem.IsAndroid() && !UiPlatform.IsTelevision
            ? new TunnelNoticeChoice(mode => _ = SetSettingAsync(SettingKeys.TunnelNotice, mode))
            : null;
        Background = new(BackgroundLimitsBridge.Read, BackgroundLimitsBridge.Open, NoticeChoice);
        Loc.Instance.CultureChanged += OnCultureChanged;
    }

    internal void AttachHost(MainWindowViewModel host) => _host = host;

    /// <summary>
    /// Engine version label, or the localized placeholder when the agent reports none.
    /// </summary>
    public string AmneziaVersion => string.IsNullOrEmpty(EngineVersion) ? Loc.Instance.Get("MainVm_NotAvailable") : EngineVersion;

    /// <summary>
    /// Whether the build carries a baked build target, so the About build-type row is shown.
    /// </summary>
    public bool HasBuildType => !string.IsNullOrEmpty(BuildTarget);

    /// <summary>
    /// Project site in the language of the window, shown in About and opened by its link.
    /// </summary>
    public string ProjectUrl => SiteUrlFor(Loc.Instance.Culture);

    /// <summary>
    /// Site home page for a culture: the Russian page for Russian, the English one for any other.
    /// </summary>
    internal static string SiteUrlFor(System.Globalization.CultureInfo culture)
    {
        const string site = "https://bor-project.github.io/amneziageo/";
        return culture.TwoLetterISOLanguageName == "ru" ? site + "index.ru.html" : site;
    }

    /// <summary>
    /// Human-readable build type from the baked target: architecture plus payload (e.g. "x64 · SCD").
    /// </summary>
    public string BuildType => FormatBuildType(BuildTarget);

    // Turns "win-<arch>" / "win-<arch>-fdd" into "<arch> · SCD" / "<arch> · FDD"; the unmarked payload is
    // self-contained, so a target with no "-fdd" suffix reads as SCD.
    private static string FormatBuildType(string target)
    {
        if (string.IsNullOrEmpty(target))
        {
            return string.Empty;
        }

        var body = target.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? target["win-".Length..] : target;
        var dash = body.IndexOf('-');
        var arch = dash >= 0 ? body[..dash] : body;
        var payload = dash >= 0 && body[(dash + 1)..].Equals("fdd", StringComparison.OrdinalIgnoreCase) ? "FDD" : "SCD";
        return $"{arch} · {payload}";
    }

    public string UpdateVersionBadgeText => Loc.Instance.Get("Main_UpdateAvailableVersion", UpdateVersion);

    private bool HasReadyUpdate => OperatingSystem.IsWindows() && UpdateDownloaded;

    public bool UpdateBannerVisible => HasReadyUpdate
        ? !string.Equals(_downloadedVersion, _prefs.DismissedReadyUpdateVersion, StringComparison.Ordinal)
        : UpdateOfferBannerVisible;

    public string UpdateBannerText => HasReadyUpdate
        ? Loc.Instance.Get(UpdateInstalling ? "MainVm_UpdateInstalling" : "MainVm_UpdateReadyToInstall")
        : Loc.Instance.Get("Main_UpdateBanner", UpdateVersion);

    /// <summary>
    /// Whether an update URL is configured (baked into the build from installer.config.json). When false the
    /// update section and its check control are hidden - there is nothing to check against.
    /// </summary>
    public bool HasUpdateUrl => !string.IsNullOrWhiteSpace(UpdateUrl);

    /// <summary>
    /// Set once the installer has been launched and the app is shutting down to be replaced, so the host does
    /// not resurrect a window during teardown.
    /// </summary>
    public bool InstallerLaunched { get; private set; }

    /// <summary>
    /// Sets the host runner that performs a download under the process-alive pin (#21).
    /// </summary>
    public void SetPinnedDownloadRunner(Action runner) => _pinnedDownloadRunner = runner;

    /// <summary>
    /// Downloads the setup of an offer and returns the file to run.
    /// </summary>
    internal Func<UpdateOffer, IProgress<(int Percent, bool Restart)>, Func<string, Task>, CancellationToken, Task<string>> Fetch { get; set; } = DownloadSetupAsync;

    /// <summary>
    /// Whether the last download was cancelled by a host relay (an exit), so a windowless worker exits rather
    /// than surfacing the window (#21).
    /// </summary>
    public bool WasDownloadCancelledByHost { get; private set; }

    /// <summary>
    /// Show the download button only when idle: not while a download runs (then it is Cancel), not once the
    /// setup is downloaded and not while the system installer holds it (then it is Install).
    /// </summary>
    public bool ShowDownloadButton => !UpdateDownloading && !UpdateDownloaded && !UpdateInstalling;

    public bool CanCheckUpdate => HasUpdateUrl && !_applying && !UpdateChecking && !_agentUpdateBusy && !UpdateDownloading && !UpdateInstalling;

    public bool CanDownloadUpdate => !_applying && !UpdateChecking && !_agentUpdateBusy && !UpdateInstalling && !UpdateDownloading && !UpdateDownloaded;

    public bool CanInstallUpdate => UpdateDownloaded && !_applying && !UpdateChecking && !_agentUpdateBusy && !UpdateInstalling;

    public string CheckUpdateText => Loc.Instance.Get(UpdateChecking
        ? "MainVm_UpdateChecking"
        : UpdateAvailable ? "Main_RecheckUpdatesButton" : "Main_CheckUpdatesButton");

    /// <summary>
    /// Whether a download is actively streaming and not yet ready. Drives the percent label and the cancel
    /// control: both drop once the setup is downloaded (Install takes over) or the percent reaches 100.
    /// </summary>
    public bool DownloadActive => UpdateDownloading && !UpdateDownloaded && UpdateDownloadPercent < 100;

    /// <summary>
    /// Whether the normal general page is shown (not a bundle export/import sub-view).
    /// </summary>
    public bool IsGeneralMain => BundleMode == BundleMode.None;

    public bool IsBundleExport => BundleMode == BundleMode.Export;

    public bool IsBundleImport => BundleMode == BundleMode.Import;

    /// <summary>
    /// Applies the version and update-related snapshot fields; a freshly available version raises the banner.
    /// </summary>
    public void Apply(StatusSnapshot snapshot)
    {
        _tunnelActive = snapshot.Active;
        AppVersion = $"AmneziaGeo {(string.IsNullOrEmpty(snapshot.AgentVersion) ? "-" : snapshot.AgentVersion)}";
        VpnEngines = snapshot.SupportsXray ? "AmneziaWG, Xray" : "AmneziaWG";
        EngineVersion = snapshot.EngineVersion;
        BuildTarget = snapshot.BuildTarget;

        // Seed the update setting without echoing an autosave push back to the agent.
        _suppressSettingPush = true;
        OfferChannels(UpdateChannels.Offered(snapshot.ReleaseChannel, ChannelOf(snapshot), snapshot.TestUpdateAvailable));
        SelectedChannelIndex = ChannelIndex(snapshot);
        _suppressSettingPush = false;
        NoticeChoice?.Apply(snapshot.TunnelNotice);

        var completedCheck = _agentChecking && !snapshot.UpdateChecking && !_manualChecking;
        var previousVersion = UpdateVersion;
        UpdateUrl = snapshot.UpdateUrl;
        _agentChecking = snapshot.UpdateChecking;
        _agentUpdateBusy = snapshot.UpdateDownloading || snapshot.UpdateInstalling;
        NotifyUpdateActionsChanged();
        UpdateChecking = _manualChecking || _agentChecking;

        CheckUpdatesOnOpen();

        _offer = UpdateOffer.Of(snapshot);
        UpdateAvailable = snapshot.UpdateAvailable;
        UpdateVersion = snapshot.UpdateVersion;
        UpdateDescription = snapshot.UpdateDescription;

        if (_agentUpdates)
        {
            ApplyAgentDownloadState(snapshot);
        }
        else
        {
            ApplyOwnDownloadState(snapshot);
        }

        if (UpdateChecking)
        {
            UpdateCheckFailed = false;
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateChecking");
        }
        else if (completedCheck)
        {
            UpdateCheckFailed = snapshot.UpdateCheckFailed;
            var noUpdates = snapshot.UpdateChannel == UpdateChannels.Test && string.IsNullOrEmpty(snapshot.UpdateVersion)
                ? "Agent_NoUpdates"
                : "MainVm_UpToDate";
            UpdateStatus = Loc.Instance.Get(snapshot.UpdateCheckFailed ? "Agent_UpdateCheckFailed"
                : !snapshot.UpdateAvailable ? noUpdates
                : string.Equals(previousVersion, snapshot.UpdateVersion, StringComparison.Ordinal) ? "MainVm_UpdateUnchanged" : "MainVm_UpdateFound");
        }

        if (snapshot.UpdateAvailable && !string.IsNullOrEmpty(snapshot.UpdateVersion))
        {
            if (!string.Equals(snapshot.UpdateVersion, _bannerUpdateVersion, StringComparison.Ordinal))
            {
                _bannerUpdateVersion = snapshot.UpdateVersion;
                UpdateOfferBannerVisible = TakeBannerTurn(snapshot.UpdateVersion);
            }
        }
        else
        {
            UpdateOfferBannerVisible = false;
            _bannerUpdateVersion = null;
        }

        _hasUpdateSnapshot = true;
        _updateCheckCompleted = snapshot.UpdateCheckCompleted;
        UpdateStateChanged?.Invoke();
    }

    private void NotifyUpdateActionsChanged()
    {
        OnPropertyChanged(nameof(CanCheckUpdate));
        OnPropertyChanged(nameof(CanDownloadUpdate));
        OnPropertyChanged(nameof(CanInstallUpdate));
        CheckUpdateCommand.NotifyCanExecuteChanged();
        DownloadUpdateCommand.NotifyCanExecuteChanged();
        ApplyUpdateCommand.NotifyCanExecuteChanged();
    }

    // Offers the banner once per version: the mark is kept in the preferences, so a restart brings it back no more.
    private bool TakeBannerTurn(string version)
    {
        if (string.Equals(version, _prefs.ShownUpdateVersion, StringComparison.Ordinal))
        {
            return false;
        }

        _prefs.ShownUpdateVersion = version;
        _prefs.Save();
        return true;
    }

    // Windows: this process owns the setup byte-pump, so the snapshot only carries what another window did.
    private void ApplyOwnDownloadState(StatusSnapshot snapshot)
    {
        // A cancel was requested (e.g. the tray is exiting during a download): abort the in-flight byte-pump so
        // it deletes its partial and returns to the available state (#21). Null-guarded, so a stale request after
        // the download already ended is a no-op. The flag lets a windowless worker exit instead of surfacing the
        // launcher when the cancel came from an exit.
        if (snapshot.UpdateCancelRequested && _downloadCts is not null)
        {
            WasDownloadCancelledByHost = true;
            _downloadCts.Cancel();
        }

        // The agent reports a download running but this single-instance process is not the one doing it: a prior
        // owner died without reporting (e.g. a force-killed exit), so clear the stale phase to recover the tray's
        // exit-confirm and state (#21).
        if (snapshot.UpdateDownloading && _downloadCts is null)
        {
            _ = ReportDownloadAsync("idle", 0, string.Empty, string.Empty);
        }

        var setupCleared = !snapshot.UpdateDownloaded && _downloadCts is null && !_applying;
        if (UpdateDownloaded && (setupCleared || !string.Equals(snapshot.UpdateVersion, _downloadedVersion, StringComparison.Ordinal)))
        {
            UpdateDownloaded = false;
            _downloadedSetupPath = null;
            _downloadedVersion = null;
        }

        // Adopts the installer downloaded by the background process.
        if (snapshot.UpdateDownloaded && !string.IsNullOrEmpty(snapshot.UpdateSetupPath)
            && _downloadedSetupPath is null && _downloadCts is null && !_applying)
        {
            _downloadedSetupPath = snapshot.UpdateSetupPath;
            _downloadedVersion = snapshot.UpdateVersion;
            UpdateDownloaded = true;
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateReadyToInstall");
        }

        // A setup this or another window started holds the install until it ends.
        var installing = _applying || snapshot.UpdateInstalling;
        if (installing != UpdateInstalling)
        {
            UpdateInstalling = installing;
            UpdateStatus = installing ? Loc.Instance.Get("MainVm_UpdateInstalling") : string.Empty;
        }
    }

    // Linux: the agent runs the download and the install, so the window follows the phase it publishes.
    private void ApplyAgentDownloadState(StatusSnapshot snapshot)
    {
        var starting = _downloadCts is not null && !snapshot.UpdateDownloaded && !snapshot.UpdateDownloadFailed;
        UpdateDownloading = snapshot.UpdateDownloading || starting;
        UpdateDownloadPercent = starting && !snapshot.UpdateDownloading ? 0 : snapshot.UpdateDownloadPercent;

        // The install keeps the downloaded state: dropping it while the system dialogs are up put Download and
        // Check back on screen under a status line that reads "installing".
        UpdateDownloaded = snapshot.UpdateDownloaded;
        UpdateInstalling = snapshot.UpdateInstalling;
        _downloadedSetupPath = snapshot.UpdateSetupPath;
        _downloadedVersion = snapshot.UpdateVersion;

        // The agent comes back on the new version; this window keeps the old one until it is restarted too.
        if (_installingVersion is { Length: > 0 } installing
            && string.Equals(snapshot.AgentVersion, installing, StringComparison.Ordinal))
        {
            _installingVersion = null;
            _agentPhase = string.Empty;
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateRestartApp");
            return;
        }

        // Only a phase change writes the status line, so a manual check's own result is not overwritten.
        var phase = UpdatePhaseKey(snapshot);
        if (!string.Equals(phase, _agentPhase, StringComparison.Ordinal))
        {
            _agentPhase = phase;
            UpdateStatus = phase.Length == 0 ? string.Empty : Loc.Instance.Get(phase);
        }
    }

    // Resource key for the phase the agent publishes; empty while it is idle.
    private static string UpdatePhaseKey(StatusSnapshot snapshot)
    {
        if (snapshot.UpdateInstalling)
        {
            return "MainVm_UpdateInstalling";
        }

        if (snapshot.UpdateDownloadFailed)
        {
            return "MainVm_UpdateDownloadFailed";
        }

        if (snapshot.UpdateDownloading)
        {
            return "MainVm_UpdateDownloading";
        }

        return snapshot.UpdateDownloaded ? "MainVm_UpdateReadyToInstall" : string.Empty;
    }

    /// <summary>
    /// Requests an update check when the window opens.
    /// </summary>
    public void BeginAutoUpdateChecks()
    {
        if (_autoUpdateTimer is not null)
        {
            return;
        }

        // До принятия условий окно само на сервер обновлений не ходит.
        if (!LegalTexts.Accepted(_prefs))
        {
            _autoChecksWanted = true;
            return;
        }

        _autoChecksStarted = true;
        _autoCheckArmed = true;
        if (!OperatingSystem.IsWindows())
        {
            _autoUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
            _autoUpdateTimer.Tick += (_, _) => _ = SilentCheckUpdateAsync();
            _autoUpdateTimer.Start();
        }

        CheckUpdatesOnOpen();
    }

    /// <summary>
    /// Запускает проверки обновлений, отложенные до принятия условий.
    /// </summary>
    public void TermsAccepted()
    {
        if (!_autoChecksWanted)
        {
            return;
        }

        _autoChecksWanted = false;
        BeginAutoUpdateChecks();
    }

    internal void ResetUpdateConnection()
    {
        _updateConnectionRevision++;
        _hasUpdateSnapshot = false;
        _updateCheckCompleted = null;
        UpdateUrl = string.Empty;
        _autoCheckArmed = _autoChecksStarted;
    }

    private void CheckUpdatesOnOpen()
    {
        if (_autoCheckArmed && HasUpdateUrl)
        {
            _autoCheckArmed = false;
            _ = SilentCheckUpdateAsync();
        }
    }

    // Ссылка «О приложении» открывает текст в окне.
    [RelayCommand]
    private void OpenLegal(string document)
    {
        _host?.ShowLegal(document);
    }

    // Requests an update check in the background.
    private async Task SilentCheckUpdateAsync()
    {
        if (!HasUpdateUrl)
        {
            return;
        }

        try
        {
            await _connection.SendCommandRawAsync(new IpcCommand(IpcContract.OpCheckUpdate, ["silent", IpcContract.CheckUpdateDetached]));
        }
        catch
        {
        }
    }

    [RelayCommand(CanExecute = nameof(CanCheckUpdate))]
    private async Task CheckUpdate()
    {
        if (!CanCheckUpdate)
        {
            return;
        }

        _host?.Home.ClearUpdateFaultMute();
        var previous = UpdateVersion;
        _manualChecking = true;
        UpdateCheckFailed = false;
        UpdateChecking = true;
        CancelUpToDateAutoHide();
        UpdateStatus = Loc.Instance.Get("MainVm_UpdateChecking");
        // The URL is baked into the build (installer config), not user-entered; just ask for a check. The raw reply
        // keeps its localization key so the check can tell up-to-date from available from an error (#3).
        try
        {
            var ack = await _connection.SendCommandRawAsync(new IpcCommand(IpcContract.OpCheckUpdate, []));
            ApplyCheckResult(ack, previous);
        }
        catch
        {
            UpdateCheckFailed = true;
            UpdateStatus = Loc.Instance.Get("Agent_UpdateCheckFailed");
        }
        finally
        {
            _manualChecking = false;
            UpdateChecking = _agentChecking;
            UpdateStateChanged?.Invoke();
        }
    }

    // Maps the check reply to the status line: up-to-date shows a transient notice, an offer clears the line for
    // the badge and download button, an error leaves a message the Check button retries (#3).
    private void ApplyCheckResult(IpcAck ack, string previous)
    {
        UpdateCheckFailed = !ack.Ok;
        IpcMessage.TryParse(ack.Message, out var key, out var args);
        switch (key)
        {
            case "Agent_UpToDate":
                UpdateStatus = Loc.Instance.Get("MainVm_UpToDate");
                StartUpToDateAutoHide(UpdateStatus);
                break;
            case "Agent_NoUpdates":
                UpdateStatus = Loc.Instance.Get(key);
                StartUpToDateAutoHide(UpdateStatus);
                break;
            case "Agent_UpdateAvailable":
                UpdateStatus = Loc.Instance.Get(args.Length > 0 && string.Equals(previous, args[0], StringComparison.Ordinal)
                    ? "MainVm_UpdateUnchanged"
                    : "MainVm_UpdateFound");
                break;
            default:
                UpdateStatus = string.IsNullOrEmpty(key) ? Loc.Instance.Get("Agent_UpdateCheckFailed") : Loc.Instance.Get(key, args);
                break;
        }
    }

    // Hides the transient up-to-date notice after five seconds, unless a newer status has already replaced it (#3).
    private void StartUpToDateAutoHide(string message)
    {
        CancelUpToDateAutoHide();
        var cts = new CancellationTokenSource();
        _upToDateCts = cts;
        _ = HideStatusAfterDelayAsync(message, cts.Token);
    }

    private async Task HideStatusAfterDelayAsync(string message, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (string.Equals(UpdateStatus, message, StringComparison.Ordinal))
        {
            UpdateStatus = string.Empty;
        }
    }

    private void CancelUpToDateAutoHide()
    {
        _upToDateCts?.Cancel();
        _upToDateCts?.Dispose();
        _upToDateCts = null;
    }

    /// <summary>
    /// Downloads the setup and stops. Installing is a separate, explicit step (#154). Routed through the host so
    /// the byte-pump runs under the process-alive pin: closing a window then cannot abort it (#21).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    private void DownloadUpdate()
    {
        if (!CanDownloadUpdate || !_offer.Downloadable)
        {
            return;
        }

        if (_agentUpdates)
        {
            _ = DownloadFromAgentAsync();
            return;
        }

        if (_pinnedDownloadRunner is not null)
        {
            _pinnedDownloadRunner();
        }
        else
        {
            _ = DownloadCoreAsync();
        }
    }

    private async Task DownloadFromAgentAsync()
    {
        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        UpdateDownloadPercent = 0;
        UpdateDownloading = true;
        UpdateStatus = Loc.Instance.Get("MainVm_UpdateDownloading");
        var version = _offer.Version;
        var args = OperatingSystem.IsAndroid() ? new[] { version } : Array.Empty<string>();
        var command = new IpcCommand(IpcContract.OpDownloadUpdate, args);
        var started = await StartUpdateTransferAsync(version, command, cts.Token);
        _downloadCts = null;

        if (!started)
        {
            UpdateDownloading = false;
        }
        else if (cts.IsCancellationRequested)
        {
            await SendUpdateCommandAsync(IpcContract.OpCancelUpdateDownload);
        }
    }

    private async Task<bool> StartUpdateTransferAsync(
        string version,
        IpcCommand command,
        CancellationToken ct,
        bool installing = false)
    {
        const string busy = "Agent_UpdateOperationRunning";
        var waiting = Stopwatch.StartNew();
        var linuxInstall = installing && OperatingSystem.IsLinux();
        var requestedOffer = linuxInstall ? _offer : null;

        bool StillCurrent()
        {
            return _offer.Downloadable && _offer.Version == version
                && (!installing || UpdateDownloaded && _downloadedVersion == version)
                && (requestedOffer is null || requestedOffer == _offer);
        }

        bool WaitSettled(long completed, long connectionRevision)
        {
            return _hasUpdateSnapshot && (!StillCurrent() || _updateCheckCompleted > completed
                || linuxInstall && _updateConnectionRevision != connectionRevision);
        }
        try
        {
            while (!ct.IsCancellationRequested && waiting.Elapsed < UpdateTransferTimeout)
            {
                if (!StillCurrent())
                {
                    UpdateStatus = Loc.Instance.Get("Agent_UpdateOfferChanged");
                    return false;
                }

                var connectionRevision = _updateConnectionRevision;
                var ack = await _connection.SendCommandRawAsync(command);
                if (ack.Ok)
                {
                    return true;
                }

                if (!IpcMessage.TryParse(ack.Message, out var key, out var args))
                {
                    UpdateStatus = ack.Message;
                    return false;
                }

                if (key != busy)
                {
                    UpdateStatus = Loc.Instance.Get(key, args);
                    return false;
                }

                if (ack.UpdateCheckAfter is { } completed)
                {
                    var remaining = UpdateTransferTimeout - waiting.Elapsed;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    if (!await WaitForUpdateStateAsync(() => WaitSettled(completed, connectionRevision), remaining, ct))
                    {
                        break;
                    }
                }
                else if (linuxInstall || OperatingSystem.IsAndroid())
                {
                    break;
                }
                else
                {
                    await Task.Delay(250);
                }
            }

            UpdateStatus = ct.IsCancellationRequested ? string.Empty : Loc.Instance.Get(busy);
            return false;
        }
        catch (Exception ex)
        {
            ClientLog.Error("starting update transfer failed", ex);
            var key = installing ? "Agent_UpdateCheckFailed" : "MainVm_UpdateDownloadFailed";
            UpdateStatus = Loc.Instance.Get(key);
            return false;
        }
    }

    // The setup byte-pump: streams the installer, reporting each phase to the agent. A cancel deletes what came in
    // and returns to the available state; a failure latches the tray warning ("failed") and keeps what came in for
    // the next attempt.
    private async Task DownloadCoreAsync()
    {
        if (!_offer.Downloadable || !CanDownloadUpdate)
        {
            return;
        }

        var requestedVersion = _offer.Version;
        WasDownloadCancelledByHost = false;
        CancelUpToDateAutoHide();
        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        UpdateCheckFailed = false;
        UpdateDownloadPercent = 0;
        UpdateDownloading = true;
        _reportedPercent = 0;
        UpdateStatus = Loc.Instance.Get("MainVm_UpdateDownloading");
        var start = new IpcCommand(IpcContract.OpReportUpdateDownload, ["downloading", "0", string.Empty, requestedVersion, "0"]);
        if (!await StartUpdateTransferAsync(requestedVersion, start, cts.Token))
        {
            _downloadCts = null;
            UpdateDownloading = false;
            return;
        }

        var offer = _offer;
        try
        {
            if (!offer.Downloadable || offer.Version != requestedVersion)
            {
                UpdateStatus = offer.Downloadable ? Loc.Instance.Get("Agent_UpdateOfferChanged") : string.Empty;
                await ReportDownloadAsync("idle", 0, string.Empty, string.Empty);
                return;
            }

            cts.Token.ThrowIfCancellationRequested();
            var progress = new Progress<(int Percent, bool Restart)>(p => ReportDownloadProgress(p, offer.Version));
            _downloadedSetupPath = await Fetch(offer, progress, LogToAgentAsync, cts.Token);
            _downloadedVersion = offer.Version;
            UpdateDownloaded = true;
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateReadyToInstall");
            await ReportDownloadAsync("downloaded", 100, _downloadedSetupPath, offer.Version);
        }
        catch (OperationCanceledException)
        {
            SetupDownloads.Drop(SetupDownloads.Folder, SetupName(offer.Url));
            UpdateStatus = string.Empty;
            UpdateDownloadPercent = 0;
            await ReportDownloadAsync("idle", 0, string.Empty, string.Empty);
        }
        catch (Exception ex)
        {
            // Show a friendly line; the raw error goes to the agent log for diagnostics. The "failed" phase drives
            // the tray warning balloon (#8).
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateDownloadFailed");
            await LogToAgentAsync($"update download failed: {ex}");
            await ReportDownloadAsync("failed", 0, string.Empty, string.Empty);
        }
        finally
        {
            UpdateDownloading = false;
            _downloadCts = null;
        }
    }

    // Reports download progress to the window and tray.
    private void ReportDownloadProgress((int Percent, bool Restart) progress, string version)
    {
        UpdateDownloadPercent = progress.Restart ? 0 : Math.Min(99, Math.Max(UpdateDownloadPercent, progress.Percent));
        if (!progress.Restart && (!_progressReport.IsCompleted || UpdateDownloadPercent == _reportedPercent))
        {
            return;
        }

        _reportedPercent = UpdateDownloadPercent;
        _progressReport = ReportDownloadAsync("downloading", UpdateDownloadPercent, string.Empty, version);
    }

    // Reports the setup download phase to the agent so the tray and every window share one state.
    private async Task<bool> ReportDownloadAsync(string phase, int percent, string path, string version, int installer = 0)
    {
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(
                IpcContract.OpReportUpdateDownload,
                [
                    phase,
                    percent.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    path,
                    version,
                    installer.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ]));
            if (!ack.Ok)
            {
                UpdateStatus = ack.Message;
            }

            return ack.Ok;
        }
        catch
        {
            UpdateStatus = Loc.Instance.Get("Agent_UpdateCheckFailed");
            return false;
        }
    }

    /// <summary>
    /// Aborts the in-progress setup download.
    /// </summary>
    [RelayCommand]
    private void CancelDownload()
    {
        if (_downloadCts is { } download)
        {
            download.Cancel();
        }
        else if (_agentUpdates)
        {
            _ = SendUpdateCommandAsync(IpcContract.OpCancelUpdateDownload);
        }
    }

    // Relays an update command to the agent that owns the flow.
    private async Task SendUpdateCommandAsync(string op)
    {
        try
        {
            var ack = await _connection.SendCommandAsync(new IpcCommand(op, []));
            if (!ack.Ok)
            {
                UpdateStatus = ack.Message;
            }
        }
        catch (Exception ex)
        {
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateError", ex.Message);
        }
    }

    // Forwards a diagnostic line to the agent log; the UI process keeps no log of its own.
    private async Task LogToAgentAsync(string message)
    {
        try
        {
            await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpLogClient, [message]));
        }
        catch
        {
            // Best-effort: the failure is already surfaced to the user.
        }
    }

    /// <summary>
    /// Verifies the already-downloaded setup against the published hash, then launches it and quits the app.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanInstallUpdate))]
    private async Task ApplyUpdate(CancellationToken ct)
    {
        if (!CanInstallUpdate || string.IsNullOrEmpty(_downloadedSetupPath))
        {
            return;
        }

        // The Linux packages are installed by the agent: it holds root and outlives the restart the install
        // triggers, so the window only asks for it and waits for the version to change.
        UpdateCheckFailed = false;
        if (_agentUpdates)
        {
            var requestedVersion = _offer.Version;
            var command = new IpcCommand(IpcContract.OpApplyUpdate, [requestedVersion]);
            _applying = true;
            _installingVersion = requestedVersion;
            _agentPhase = "MainVm_UpdateInstalling";
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateInstalling");
            NotifyUpdateActionsChanged();
            try
            {
                if (!await StartUpdateTransferAsync(requestedVersion, command, ct, installing: true))
                {
                    _installingVersion = null;
                    _agentPhase = string.Empty;
                }
            }
            finally
            {
                _applying = false;
                NotifyUpdateActionsChanged();
            }

            return;
        }

        var setupPath = _downloadedSetupPath;
        var version = _downloadedVersion ?? UpdateVersion;

        // A setup already running from this file is the install in progress.
        if (SetupRunning(setupPath))
        {
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateInstalling");
            return;
        }

        _applying = true;
        UpdateInstalling = true;
        var prepare = new IpcCommand(IpcContract.OpReportUpdateDownload, ["preparing", "100", setupPath, version, "0"]);
        if (!await StartUpdateTransferAsync(version, prepare, CancellationToken.None, installing: true))
        {
            _applying = false;
            UpdateInstalling = false;
            return;
        }

        // Verify integrity before running the installer; a mismatch drops the file and returns to the download
        // step. A manifest without a hash (legacy) verifies as trusted so the flow still works.
        UpdateStatus = Loc.Instance.Get("MainVm_UpdateVerifying");
        var offer = _offer;
        if (!await VerifySetupAsync(setupPath, SetupDownloads.DigestFor(setupPath, offer.Asset, offer.Sha256)))
        {
            _applying = false;
            UpdateInstalling = false;
            TryDeletePartial(setupPath);
            _downloadedSetupPath = null;
            _downloadedVersion = null;
            UpdateDownloaded = false;
            await ReportDownloadAsync("idle", 0, string.Empty, string.Empty);
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateVerifyFailed");
            return;
        }

        if (!_hasUpdateSnapshot || !_offer.Downloadable || _offer.Version != version
            || !UpdateDownloaded || _downloadedSetupPath != setupPath)
        {
            _applying = false;
            UpdateInstalling = false;
            await ReportDownloadAsync("idle", 0, string.Empty, string.Empty);
            UpdateStatus = Loc.Instance.Get("Agent_UpdateOfferChanged");
            return;
        }

        UpdateStatus = Loc.Instance.Get("MainVm_UpdateLaunching");
        try
        {
            // Full display (no /passive) so the run shows its progress, but every choice is already made here and
            // passed on the command line: the BA skips its options step and applies straight away. UseShellExecute
            // lets the bundle elevate (UAC) once.
            using var setup = Process.Start(new ProcessStartInfo(setupPath)
            {
                UseShellExecute = true,
                Arguments = BuildInstallerArguments(),
            });

            InstallerLaunched = true;

            // The agent holds the install until this setup ends.
            await ReportDownloadAsync("installing", 100, setupPath, version, setup?.Id ?? 0);

            // Quit so the installer can replace the app's in-use files.
            if (Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        }
        catch (Exception ex)
        {
            _applying = false;
            UpdateInstalling = false;
            await ReportDownloadAsync("downloaded", 100, setupPath, version);
            UpdateStatus = Loc.Instance.Get("MainVm_UpdateError", ex.Message);
        }
    }

    // The installer command line for an in-app update. UPDATEFLOW=1 marks the flow and, with the options
    // supplied here, tells the BA to run without its options step: the geo bases are left to the app's own
    // scheduled check, the settings are never reset, each shortcut is asked for only where one already exists,
    // and the connection is redialled only when the tunnel was up. UPDATEORIGIN / UPDATEVIEW carry where to
    // return - the window on its current view, or the tray with a notification; the BA records them only once
    // the update applied, so a cancelled or failed run leaves no stale resume behind.
    private string BuildInstallerArguments()
    {
        var windowed = _host is { CurrentSurface: not "none" };
        var tunnelActive = _host?.Home.IsTunnelActive ?? _tunnelActive;
        var currentView = _host?.CurrentView ?? "home";
        return string.Join(' ',
            "UPDATEFLOW=1",
            "LAUNCHAFTER=1",
            "DOWNLOADLISTS=0",
            "DELETECONFIG=0",
            $"AUTOCONNECT={Flag(tunnelActive)}",
            $"DESKTOPSHORTCUT={Flag(HasShortcut(Environment.SpecialFolder.CommonDesktopDirectory, string.Empty))}",
            $"STARTMENUSHORTCUT={Flag(HasShortcut(Environment.SpecialFolder.CommonPrograms, "AmneziaGeo"))}",
            $"SHOWCONSOLE={Flag(windowed)}",
            $"UPDATEORIGIN={(windowed ? "ui" : "none")}",
            $"UPDATEVIEW={currentView}");
    }

    private static string Flag(bool value) => value ? "1" : "0";

    // Whether the shortcut the installer lays down is on disk; both live in the all-users locations the MSI
    // writes them to, so a shortcut the user removed stays removed by the update.
    private static bool HasShortcut(Environment.SpecialFolder folder, string subFolder)
    {
        try
        {
            var root = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            return File.Exists(Path.Combine(root, subFolder, "AmneziaGeo.lnk"));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Background download entry point (tray balloon / menu "Download update"): waits for the update info to
    /// arrive, downloads the setup, and stops. Installing is a separate user step (#7). No-op when no update is
    /// on offer or it is already downloaded.
    /// </summary>
    public async Task RunBackgroundDownloadAsync()
    {
        // Reset before the availability wait so a no-op run (nothing to download) never reads a stale flag from a
        // prior host cancel (#21).
        WasDownloadCancelledByHost = false;

        if (await WaitForUpdateReadyAsync(installing: false) && CanDownloadUpdate)
        {
            await DownloadCoreAsync();
        }
    }

    /// <summary>
    /// Background install entry point (tray balloon / menu "Install update"): waits for the downloaded setup to
    /// be seeded from the snapshot, then verifies and launches it. No-op when nothing is downloaded.
    /// </summary>
    public async Task RunApplyDownloadedAsync()
    {
        if (!_applying && await WaitForUpdateReadyAsync(installing: true) && CanInstallUpdate)
        {
            await ApplyUpdate(CancellationToken.None);
        }
    }

    private async Task<bool> WaitForUpdateReadyAsync(bool installing)
    {
        var version = default(string);
        var observed = await WaitForUpdateStateAsync(ReadyOrSuperseded, UpdateStateTimeout, CancellationToken.None);
        return observed && _offer.Downloadable && _offer.Version == version
            && (!installing || _downloadedVersion == version);

        bool ReadyOrSuperseded()
        {
            if (!_hasUpdateSnapshot)
            {
                return false;
            }

            if (version is not null && (!_offer.Available || _offer.Version != version))
            {
                return true;
            }

            if (!_offer.Available || _offer.Version.Length == 0)
            {
                return false;
            }

            version ??= _offer.Version;
            return installing
                ? CanInstallUpdate && _downloadedVersion == version && !string.IsNullOrEmpty(_downloadedSetupPath)
                : _offer.Downloadable && (CanDownloadUpdate || UpdateDownloaded);
        }
    }

    private async Task<bool> WaitForUpdateStateAsync(Func<bool> ready, TimeSpan timeout, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || ready())
        {
            return !ct.IsCancellationRequested;
        }

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateStateChanged += Observe;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            Observe();
            var expiry = Task.Delay(timeout, deadline.Token);
            var result = await Task.WhenAny(changed.Task, expiry);
            return result == changed.Task && !ct.IsCancellationRequested && ready();
        }
        finally
        {
            UpdateStateChanged -= Observe;
            deadline.Cancel();
        }

        void Observe()
        {
            if (ready())
            {
                changed.TrySetResult();
            }
        }
    }

    // Whether a process of this setup file is running.
    private static bool SetupRunning(string path)
    {
        var processes = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(path));
        foreach (var process in processes)
        {
            process.Dispose();
        }

        return processes.Length > 0;
    }

    // Hashes the downloaded setup and compares it to the manifest hash. An empty expected hash (legacy manifest)
    // passes so the flow keeps working; any read/hash failure fails closed.
    private static async Task<bool> VerifySetupAsync(string path, string expectedSha256)
    {
        if (string.IsNullOrWhiteSpace(expectedSha256))
        {
            return true;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
            return string.Equals(Convert.ToHexStringLower(hash), expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    [RelayCommand]
    private void DismissUpdateBanner()
    {
        if (HasReadyUpdate && _downloadedVersion is { } version)
        {
            _prefs.DismissedReadyUpdateVersion = version;
            _prefs.Save();
            OnPropertyChanged(nameof(UpdateBannerVisible));
        }

        UpdateOfferBannerVisible = false;
    }

    /// <summary>
    /// Repairs the Windows DNS and routing caches.
    /// </summary>
    [RelayCommand]
    private async Task RepairNetworkAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var reply = await _connection.SendCommandRawAsync(new IpcCommand(IpcContract.OpRepairNetwork, []));
            if (IpcMessage.TryParse(reply.Message, out var key, out var args))
            {
                NetworkRepairStatus = Loc.Instance.Get(key, args);
                return;
            }

            if (reply.Message is not ("not connected to agent" or "command timed out")
                && !reply.Message.StartsWith("send failed:", StringComparison.Ordinal))
            {
                NetworkRepairStatus = Loc.Instance.Get("General_NetworkRepairFailed");
                return;
            }

            var exe = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Windows.App.exe");
            Process.Start(new ProcessStartInfo(exe)
            {
                Arguments = "--heal-dns",
                UseShellExecute = true,
                Verb = "runas",
            });
            NetworkRepairStatus = Loc.Instance.Get("General_NetworkRepairDone");
        }
        catch (Exception ex)
        {
            // The user declined the elevation prompt, or the helper could not start.
            _ = LogToAgentAsync($"network repair launch failed: {ex}");
            NetworkRepairStatus = Loc.Instance.Get("General_NetworkRepairFailed");
        }
    }

    // Open the selective bundle export inline: snapshot the current catalogue into a fresh export view model.
    [RelayCommand]
    private async Task OpenBundleExport()
    {
        if (_host is not { } host)
        {
            return;
        }

        var export = new BundleExportViewModel(_connection, host.Config.Configs, host.Routing.RoutingLists)
        {
            IsCompact = IsCompact,
        };
        await export.LoadRoutingRulesAsync();
        BundleExport = export;
        BundleMode = BundleMode.Export;
    }

    // Open the bundle import inline.
    [RelayCommand]
    private void OpenBundleImport()
    {
        BundleImport = new BundleImportViewModel(_connection);
        BundleMode = BundleMode.Import;
    }

    // Back from a bundle sub-view to the general page.
    [RelayCommand]
    private void CloseBundle()
    {
        BundleMode = BundleMode.None;
        BundleExport = null;
        BundleImport = null;
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (_syncingCombos)
        {
            return;
        }

        if (value < 0)
        {
            RestoreCombos();
            return;
        }

        var token = TokenForLanguageIndex(value);
        _prefs.Language = token;
        _prefs.Save();
        Loc.Instance.SetCulture(token);
    }

    partial void OnSelectedThemeIndexChanged(int value)
    {
        if (_syncingCombos)
        {
            return;
        }

        if (value < 0)
        {
            RestoreCombos();
            return;
        }

        _prefs.Theme = TokenForThemeIndex(value);
        _prefs.Save();
        if (Application.Current is not null)
        {
            Application.Current.RequestedThemeVariant = ThemeVariantForIndex(value);
        }
    }

    partial void OnRoutingWarningsChanged(bool value)
    {
        _prefs.RoutingWarnings = value;
        _prefs.Save();
    }

    partial void OnShowHomeRoutingChanged(bool value)
    {
        _prefs.ShowHomeRouting = value;
        _prefs.Save();
    }

    partial void OnShowHomeProxyChanged(bool value)
    {
        _prefs.ShowHomeProxy = value;
        _prefs.Save();
    }

    partial void OnSelectedChannelIndexChanged(int value)
    {
        if (!_suppressSettingPush && value >= 0 && value < UpdateChannels.All.Count)
        {
            _ = SetSettingAsync(SettingKeys.UpdateChannel, UpdateChannels.All[value]);
        }
    }

    // The channel the agent reads; an agent that names none tells it by the switch of the prereleases.
    private static string ChannelOf(StatusSnapshot snapshot) =>
        snapshot.UpdateChannel.Length > 0 ? snapshot.UpdateChannel : UpdateChannels.Of(snapshot.AllowPrerelease);

    private static int ChannelIndex(StatusSnapshot snapshot)
    {
        var index = UpdateChannels.All.ToList().IndexOf(ChannelOf(snapshot));
        return index < 0 ? 0 : index;
    }

    private static string ChannelLabel(string channel) => channel switch
    {
        UpdateChannels.Beta => Loc.Instance.Get("General_ChannelBeta"),
        UpdateChannels.Test => Loc.Instance.Get("General_ChannelTest"),
        _ => Loc.Instance.Get("General_ChannelStable"),
    };

    // Lays the channels the build offers; the test channel leaves and comes back at the end of the list.
    private void OfferChannels(IReadOnlyList<string> offered)
    {
        while (Channels.Count > offered.Count)
        {
            Channels.RemoveAt(Channels.Count - 1);
        }

        while (Channels.Count < offered.Count)
        {
            Channels.Add(ChannelLabel(offered[Channels.Count]));
        }
    }

    private async Task SetSettingAsync(string key, string value)
    {
        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetSetting, [key, value]));
    }

    private void OnCultureChanged()
    {
        // Replacing the selected item string resets the index-bound ComboBox to -1; capture and restore it.
        var language = SelectedLanguageIndex;
        var theme = SelectedThemeIndex;
        var channel = SelectedChannelIndex;

        _syncingCombos = true;
        _suppressSettingPush = true;
        try
        {
            // Refresh the localized "System" entry in the language combo.
            if (Languages.Count > 0)
            {
                Languages[0] = Loc.Instance.Get("Lang_System");
            }

            // Re-localize the theme options.
            if (Themes.Count >= 3)
            {
                Themes[0] = Loc.Instance.Get("Theme_System");
                Themes[1] = Loc.Instance.Get("Theme_Light");
                Themes[2] = Loc.Instance.Get("Theme_Dark");
            }

            for (var i = 0; i < Channels.Count; i++)
            {
                Channels[i] = ChannelLabel(UpdateChannels.All[i]);
            }

            SelectedLanguageIndex = language;
            SelectedThemeIndex = theme;
            SelectedChannelIndex = channel;
        }
        finally
        {
            _syncingCombos = false;
            _suppressSettingPush = false;
        }

        // Re-raise all computed labels on a language change.
        OnPropertyChanged(string.Empty);
        Background.Relabel();
    }

    // Puts the saved choice back after a combo clears its selection.
    private void RestoreCombos()
    {
        if (_restoringCombos)
        {
            return;
        }

        _restoringCombos = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _syncingCombos = true;
                try
                {
                    SelectedLanguageIndex = IndexForLanguage(_prefs.Language);
                    SelectedThemeIndex = IndexForTheme(_prefs.Theme);
                }
                finally
                {
                    _syncingCombos = false;
                    _restoringCombos = false;
                }
            },
            DispatcherPriority.Background);
    }

    private static int IndexForLanguage(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "ru" => 1,
        "en" => 2,
        _ => 0,
    };

    private static string TokenForLanguageIndex(int index) => index switch
    {
        1 => "ru",
        2 => "en",
        _ => Loc.SystemToken,
    };

    private static int IndexForTheme(string? token) => token?.Trim().ToLowerInvariant() switch
    {
        "light" => 1,
        "dark" => 2,
        _ => 0,
    };

    private static string TokenForThemeIndex(int index) => index switch
    {
        1 => "light",
        2 => "dark",
        _ => string.Empty,
    };

    private static ThemeVariant ThemeVariantForIndex(int index) => index switch
    {
        1 => ThemeVariant.Light,
        2 => ThemeVariant.Dark,
        _ => ThemeVariant.Default,
    };

    // Where the window downloaded the setup before the downloads had a folder of their own.
    private static string LegacySetupPath => Path.Combine(Path.GetTempPath(), "AmneziaGeoSetup.exe");

    /// <summary>
    /// Deletes the downloaded setups nothing installs any more: the one earlier builds of the window left in the temp
    /// folder and those of the version running or an older one.
    /// </summary>
    public static void DropStaleSetups()
    {
        TryDeletePartial(LegacySetupPath);
        TryDeletePartial(LegacySetupPath + ".part");
        if (typeof(GeneralViewModel).Assembly.GetName().Version is { } running)
        {
            SetupDownloads.DropInstalled(SetupDownloads.Folder, running);
        }
    }

    private static string SetupName(string url) => Path.GetFileName(new Uri(url).LocalPath);

    // Downloads the setup into the downloads folder, reporting integer percent. Where the release carries a patch from
    // the version running, the update layout is put together from the installed copy and that patch; otherwise, or
    // when the layout does not come together, the whole setup is downloaded, carrying on from its partial.
    private static async Task<string> DownloadSetupAsync(
        UpdateOffer offer,
        IProgress<(int Percent, bool Restart)> progress,
        Func<string, Task> note,
        CancellationToken ct)
    {
        using var own = new HttpClient();
        var http = UpdateSources.Pinned(offer.Pin) ?? own;
        var asset = offer.Asset;
        var address = new Uri(offer.Url);
        var setup = SetupName(offer.Url);
        var folder = SetupDownloads.Folder;
        Directory.CreateDirectory(folder);
        SetupDownloads.Sweep(folder, setup);

        void Report(long done, long total)
        {
            if (total > 0)
            {
                progress.Report(((int)(done * 100 / total), false));
            }
        }

        var running = typeof(GeneralViewModel).Assembly.GetName().Version?.ToString() ?? string.Empty;
        if (UpdateFeed.PatchFor(asset, running) is { } patch)
        {
            try
            {
                var (layout, count) = await SetupDownloads
                    .StageAsync(http, address, patch, [AppContext.BaseDirectory], folder, Report, ct)
                    .ConfigureAwait(false);
                var deltas = count.Deltas > 0 ? $" ({count.Deltas} of them as deltas of the installed ones)" : string.Empty;
                await note($"update: the patch from {patch.From} carried {count.Carried} of the {count.Files} files{deltas}, {Megabytes(count.Bytes)} "
                    + $"instead of the {Megabytes(asset?.Size ?? 0)} setup, the others came from the installed copy").ConfigureAwait(false);
                return layout;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or UnauthorizedAccessException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                await note($"update: the patch from {patch.From} did not make the setup, the whole setup is downloaded: {ex.Message}").ConfigureAwait(false);
                progress.Report((0, true));
            }
        }

        var whole = SetupDownloads.WholePath(folder, setup);
        await UpdateDownload.DownloadAsync(http, address, whole, Report, ct).ConfigureAwait(false);
        SetupDownloads.DropLayout(folder, setup);
        return whole;
    }

    private static string Megabytes(long bytes) =>
        (bytes / (1024.0 * 1024)).ToString("0.0#", CultureInfo.InvariantCulture) + " MB";

    // Drops a half-written or corrupt setup after a cancelled, failed, or unverified download.
    private static void TryDeletePartial(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }
}

/// <summary>
/// Which inline view the general screen shows: the page, or a bundle export / import sub-view.
/// </summary>
internal enum BundleMode
{
    None,
    Export,
    Import,
}
