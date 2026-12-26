using System.Collections.ObjectModel;
using System.Linq;
using System.IO;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Connections screen: what the agent does with the tunnel itself, the proxy a device on this network is
/// pointed at, and the access point a device joins without being set up at all.
/// </summary>
internal partial class ConnectionsViewModel : ViewModelBase
{
    private readonly IAgentConnection _connection;

    // Set while Apply seeds the settings from the snapshot; suppresses their autosave push.
    private bool _suppressSettingPush;

    // Показ раздела подписок; со скрытым разделом автообновление работает как прежде.
    private const bool SubscriptionsShown = false;

    // How long after an edit of the accounts a snapshot is left to catch up before it may reseed the rows.
    private const int AccountEditWindowMs = 3000;

    // When the accounts were last edited here.
    private long _accountsTouchedAt;

    // The access point fields as the agent holds them; Cancel returns to them and Save moves them.
    private string _baseHotspotSsid = string.Empty;
    private string _baseHotspotPassword = string.Empty;
    private int _baseBandIndex;
    private bool _baseHotspotHidden;

    // Narrow-window layout flag, pushed by the shell.
    [ObservableProperty]
    private bool _isCompact;

    // Set by the shell while the section is on screen; the Save / Cancel bar shows only there.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    private bool _isActiveSection;

    /// <summary>
    /// Auto-connect the selected config on service start (survive a reboot).
    /// </summary>
    [ObservableProperty]
    private bool _surviveReboot;

    /// <summary>
    /// Retry a desired connection at a fixed interval while it stays inactive.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeriodicReconnectIntervalEnabled))]
    private bool _periodicReconnect;

    /// <summary>
    /// Interval between periodic auto-reconnect attempts, in seconds.
    /// </summary>
    [ObservableProperty]
    private int _reconnectIntervalSeconds = 30;

    /// <summary>
    /// Show tray notifications for connection state changes.
    /// </summary>
    [ObservableProperty]
    private bool _showNotifications = true;

    /// <summary>
    /// Keep several tunnels up at once.
    /// </summary>
    [ObservableProperty]
    private bool _multiServer;

    /// <summary>
    /// Whether the VPNs of other programs keep their adapters, ranges and servers beside the tunnel.
    /// </summary>
    [ObservableProperty]
    private bool _otherVpn = true;

    /// <summary>
    /// Re-read the subscriptions on a timer.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscriptionIntervalEnabled))]
    private bool _subscriptionAutoRefresh = true;

    /// <summary>
    /// How often subscriptions are re-read where the panel names no interval of its own, in hours.
    /// </summary>
    [ObservableProperty]
    private int _subscriptionIntervalHours = 12;

    /// <summary>
    /// The interval input is editable only while periodic reconnect is on.
    /// </summary>
    public bool PeriodicReconnectIntervalEnabled => PeriodicReconnect;

    /// <summary>
    /// The interval input is editable only while the subscriptions are re-read on a timer.
    /// </summary>
    public bool SubscriptionIntervalEnabled => SubscriptionAutoRefresh;

    /// <summary>
    /// The access point settings are editable where it can be raised.
    /// </summary>
    public bool HotspotSettingsEnabled => HotspotSupported;

    /// <summary>
    /// Whether the name and the password the agent holds are both fit to raise the point.
    /// </summary>
    public bool HotspotSavedComplete =>
        SettingKeys.IsValidHotspotSsid(_baseHotspotSsid) && SettingKeys.IsValidHotspotPassword(_baseHotspotPassword);

    /// <summary>
    /// Whether the access point switch takes a click: it turns on only on a saved name and password.
    /// </summary>
    public bool HotspotSwitchEnabled => HotspotSupported && (HotspotEnabled || HotspotSavedComplete);

    /// <summary>
    /// Whether the access point can keep its name out of the beacon here.
    /// </summary>
    public bool CanHideHotspot => OperatingSystem.IsLinux();

    /// <summary>
    /// Whether the access point fields differ from what the agent holds.
    /// </summary>
    public bool HotspotDirty => !string.Equals(HotspotSsid, _baseHotspotSsid, StringComparison.Ordinal)
        || !string.Equals(HotspotPassword, _baseHotspotPassword, StringComparison.Ordinal)
        || SelectedBandIndex != _baseBandIndex
        || HotspotHidden != _baseHotspotHidden;

    /// <summary>
    /// Whether the footer Save / Cancel bar is shown.
    /// </summary>
    public bool ShowSaveBar => IsActiveSection && HotspotDirty;

    /// <summary>
    /// Whether the footer Save button is enabled: the name and the password are each empty or valid, and both valid
    /// while the access point is on.
    /// </summary>
    public bool CanSave => HotspotDirty
        && ((HotspotSsid.Length == 0 && !HotspotEnabled) || SettingKeys.IsValidHotspotSsid(HotspotSsid))
        && ((HotspotPassword.Length == 0 && !HotspotEnabled) || SettingKeys.IsValidHotspotPassword(HotspotPassword));

    /// <summary>
    /// Whether the tunnel settings are offered (Windows only: the Android agent does not apply them).
    /// </summary>
    public bool CanConfigureConnection => OperatingSystem.IsWindows();

    /// <summary>
    /// Whether the several-servers switch is offered on this machine.
    /// </summary>
    public bool MultiServerOffered => AppFeatures.MultiServer;

    /// <summary>
    /// Whether the local proxy listens on its ports.
    /// </summary>
    [ObservableProperty]
    private bool _proxyEnabled;

    /// <summary>
    /// SOCKS5 port of the local proxy.
    /// </summary>
    [ObservableProperty]
    private string _proxySocksPort = "10808";

    /// <summary>
    /// HTTP port of the local proxy.
    /// </summary>
    [ObservableProperty]
    private string _proxyHttpPort = "10809";

    /// <summary>
    /// Whether the proxy admits a client without an account.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyAdmitsNobody))]
    private bool _proxyAnonymous;

    /// <summary>
    /// Why the listener is down; empty while it holds.
    /// </summary>
    [ObservableProperty]
    private string _proxyErrorText = string.Empty;

    /// <summary>
    /// Whether the clients of the proxy are listed under their count.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ProxyClientsGlyph))]
    private bool _isProxyClientsExpanded;

    /// <summary>
    /// How many connections the clients hold right now.
    /// </summary>
    [ObservableProperty]
    private int _proxyClientCount;

    /// <summary>
    /// Whether anyone is using the proxy right now.
    /// </summary>
    [ObservableProperty]
    private bool _hasProxyClients;

    /// <summary>
    /// Whether the proxy names an address to point a client at.
    /// </summary>
    [ObservableProperty]
    private bool _hasProxyEndpoints;

    /// <summary>
    /// Addresses a client points at, one row per front and address; every one of them is copyable.
    /// </summary>
    public ObservableCollection<ProxyEndpointRow> ProxyEndpoints { get; } = [];

    /// <summary>
    /// Clients holding a connection right now.
    /// </summary>
    public ObservableCollection<ProxyClientRow> ProxyClients { get; } = [];

    /// <summary>
    /// Accounts the proxy admits clients under.
    /// </summary>
    public ObservableCollection<ProxyAccountViewModel> ProxyAccounts { get; } = [];

    /// <summary>
    /// Collapse arrow, turned down while the clients are shown.
    /// </summary>
    public string ProxyClientsGlyph => IsProxyClientsExpanded ? "▾" : "◂";

    /// <summary>
    /// Whether the proxy only carries traffic while the tunnel is up, as it does on Android.
    /// </summary>
    public bool ProxyNeedsTunnel => OperatingSystem.IsAndroid();

    /// <summary>
    /// Whether the proxy admits nobody: a password is asked for and no account answers it.
    /// </summary>
    public bool ProxyAdmitsNobody => !ProxyAnonymous
        && !ProxyAccounts.Any(account => account.IsIpAccount
            ? account.SavedIpAccount is not null
            : account.User.Trim().Length > 0);

    // The sources of the releases as the agent last listed them, in the order of the options.
    private IReadOnlyList<UpdateSourceEntry> _updateSources = [];

    /// <summary>
    /// The sources the releases of the client can be taken from, the one the installed copy came from first.
    /// </summary>
    public ObservableCollection<UpdateSourceOption> UpdateSourceOptions { get; } = [];

    /// <summary>
    /// The source the check reads.
    /// </summary>
    [ObservableProperty]
    private int _selectedUpdateSourceIndex = -1;

    /// <summary>
    /// What kept the last check of a server from a release; empty while it went through.
    /// </summary>
    [ObservableProperty]
    private string _updateSourceErrorText = string.Empty;

    /// <summary>
    /// Whether the platform takes a source of the releases.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UpdateSourceOnPage))]
    private bool _hasUpdateSources;

    /// <summary>
    /// Whether the source of the releases heads the page, where the platform has no tunnel tab to hold it.
    /// </summary>
    public bool UpdateSourceOnPage => HasUpdateSources && !CanConfigureConnection;

    /// <summary>
    /// Bands the access point may ask for.
    /// </summary>
    public ObservableCollection<string> BandOptions { get; } =
    [
        Loc.Instance.Get("General_HotspotBandAuto"),
        Loc.Instance.Get("General_HotspotBand24"),
        Loc.Instance.Get("General_HotspotBand5"),
    ];

    /// <summary>
    /// Tab the section shows.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTunnelTab))]
    [NotifyPropertyChangedFor(nameof(IsProxyTab))]
    [NotifyPropertyChangedFor(nameof(IsWifiTab))]
    [NotifyPropertyChangedFor(nameof(ShowSubscriptions))]
    [NotifyPropertyChangedFor(nameof(ShareTabIndex))]
    private string _shareTab = DefaultTab();

    /// <summary>
    /// Whether the access point is asked for.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    [NotifyPropertyChangedFor(nameof(HotspotSettingsEnabled))]
    [NotifyPropertyChangedFor(nameof(HotspotSwitchEnabled))]
    [NotifyPropertyChangedFor(nameof(HotspotBlocked))]
    [NotifyPropertyChangedFor(nameof(HotspotBlockedText))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _hotspotEnabled;

    /// <summary>
    /// Band the access point asks for.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    [NotifyPropertyChangedFor(nameof(HotspotDirty))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private int _selectedBandIndex;

    /// <summary>
    /// Network name of the access point.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    [NotifyPropertyChangedFor(nameof(HotspotDirty))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _hotspotSsid = string.Empty;

    /// <summary>
    /// Password of the access point.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    [NotifyPropertyChangedFor(nameof(HotspotDirty))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private string _hotspotPassword = string.Empty;

    /// <summary>
    /// Whether the access point keeps its name out of the beacon.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotDirty))]
    [NotifyPropertyChangedFor(nameof(ShowSaveBar))]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    private bool _hotspotHidden;

    /// <summary>
    /// Whether the network password is shown.
    /// </summary>
    [ObservableProperty]
    private bool _isHotspotPasswordRevealed;

    /// <summary>
    /// Whether this machine can raise an access point.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotBlocked))]
    [NotifyPropertyChangedFor(nameof(HotspotBlockedText))]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    [NotifyPropertyChangedFor(nameof(HotspotSettingsEnabled))]
    [NotifyPropertyChangedFor(nameof(HotspotSwitchEnabled))]
    private bool _hotspotSupported;

    /// <summary>
    /// What keeps it from coming up; empty while nothing does.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotBlockedText))]
    private string _hotspotReason = HotspotReasons.Ready;

    /// <summary>
    /// Whether the access point is up.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    private bool _hotspotRunning;

    /// <summary>
    /// Why the access point is down; empty while it holds.
    /// </summary>
    [ObservableProperty]
    private string _hotspotErrorText = string.Empty;

    /// <summary>
    /// Band the access point took.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotHintText))]
    private string _hotspotBandActual = string.Empty;

    /// <summary>
    /// Devices on the access point right now.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotClientsText))]
    private int _hotspotClientCount;

    /// <summary>
    /// How many devices the access point admits.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HotspotClientsText))]
    private int _hotspotMaxClients;

    /// <summary>
    /// Whether this system raises an access point at all; elsewhere the section carries the proxy alone.
    /// </summary>
    public bool CanShareHotspot => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// Whether the section has more than one tab to switch between.
    /// </summary>
    public bool HasConnectionTabs => CanConfigureConnection || CanShareHotspot;

    /// <summary>
    /// Caption of the tunnel tab; empty where the tunnel settings are not offered, which drops the tab.
    /// </summary>
    public string TunnelTabText =>
        CanConfigureConnection ? Loc.Instance.Get("General_TunnelSection") : string.Empty;

    /// <summary>
    /// Whether the tunnel tab is shown.
    /// </summary>
    public bool IsTunnelTab => CanConfigureConnection && ShareTab == TunnelTab;

    /// <summary>
    /// Whether the proxy tab is shown; with a single tab it is the whole section.
    /// </summary>
    public bool IsProxyTab => !HasConnectionTabs || ShareTab == ProxyTab;

    /// <summary>
    /// Whether the access point tab is shown.
    /// </summary>
    public bool IsWifiTab => CanShareHotspot && ShareTab == WifiTab;

    /// <summary>
    /// Row of the shown tab in its list: 0 the tunnel, 1 the proxy, 2 the access point.
    /// </summary>
    public int ShareTabIndex
    {
        get => ShareTab switch
        {
            TunnelTab => 0,
            WifiTab => 2,
            _ => 1,
        };
        set
        {
            var tab = value switch
            {
                0 => TunnelTab,
                1 => ProxyTab,
                2 => WifiTab,
                _ => string.Empty,
            };
            if (tab.Length > 0)
            {
                ShareTab = tab;
            }
        }
    }

    /// <summary>
    /// Whether the subscription settings are shown: on the tunnel tab, and where there is none, on the tab that
    /// carries the section.
    /// </summary>
    public bool ShowSubscriptions => SubscriptionsShown && (CanConfigureConnection ? IsTunnelTab : IsProxyTab);

    /// <summary>
    /// Whether the access point switch stands locked: the machine raises no point, or the name and the password are
    /// not saved.
    /// </summary>
    public bool HotspotBlocked => !HotspotSupported || (!HotspotEnabled && !HotspotSavedComplete);

    /// <summary>
    /// What stands in the way of an access point on this machine. Each cause has its own remedy, so each
    /// carries its own line.
    /// </summary>
    public string HotspotBlockedText => HotspotSupported ? Loc.Instance.Get("General_HotspotNeedsName") : HotspotReason switch
    {
        HotspotReasons.NoAdapter => Loc.Instance.Get("General_HotspotNoAdapter"),
        HotspotReasons.RadioOff => Loc.Instance.Get("General_HotspotRadioOff"),
        HotspotReasons.NoApMode => Loc.Instance.Get("General_HotspotNoApMode"),
        HotspotReasons.NoTools => Loc.Instance.Get("General_HotspotNoTools"),
        HotspotReasons.ServiceOff => Loc.Instance.Get("General_HotspotServiceOff"),
        HotspotReasons.NoPlatform => Loc.Instance.Get("General_HotspotNoPlatform"),
        _ => string.Empty,
    };

    /// <summary>
    /// The line under the access point fields: what it still needs, or the band it took.
    /// </summary>
    public string HotspotHintText
    {
        get
        {
            if (!HotspotSupported || !HotspotEnabled)
            {
                return string.Empty;
            }

            if (HotspotSsid.Length == 0 || HotspotPassword.Length == 0)
            {
                return Loc.Instance.Get("General_HotspotNeedsName");
            }

            if (!SettingKeys.IsValidHotspotSsid(HotspotSsid))
            {
                return Loc.Instance.Get("General_HotspotBadSsid");
            }

            if (!SettingKeys.IsValidHotspotPassword(HotspotPassword))
            {
                return Loc.Instance.Get("General_HotspotBadPassword");
            }

            if (!HotspotRunning)
            {
                return string.Empty;
            }

            if (HotspotBandActual.Length == 0 || string.Equals(HotspotBandActual, BandToken, StringComparison.Ordinal))
            {
                return Loc.Instance.Get("General_HotspotRunning");
            }

            return HotspotBandActual == HotspotBands.Auto
                ? Loc.Instance.Get("General_HotspotBandAdapter")
                : Loc.Instance.Get("General_HotspotBandActual", BandLabel(HotspotBandActual));
        }
    }

    /// <summary>
    /// How many devices are on the access point, against how many it admits.
    /// </summary>
    public string HotspotClientsText => Loc.Instance.Get("General_HotspotClientsOf", HotspotClientCount, HotspotMaxClients);

    // Tabs the section stands on.
    private const string TunnelTab = "tunnel";
    private const string ProxyTab = "proxy";
    private const string WifiTab = "wifi";

    // Opens the section on the tunnel where it is offered, on the proxy elsewhere.
    private static string DefaultTab() => OperatingSystem.IsWindows() ? TunnelTab : ProxyTab;

    // Band the picked row stands for.
    private string BandToken => SelectedBandIndex switch
    {
        1 => HotspotBands.TwoPointFour,
        2 => HotspotBands.Five,
        _ => HotspotBands.Auto,
    };

    private static int BandIndex(string band) => HotspotBands.Of(band) switch
    {
        HotspotBands.TwoPointFour => 1,
        HotspotBands.Five => 2,
        _ => 0,
    };

    private static string BandLabel(string band) => HotspotBands.Of(band) switch
    {
        HotspotBands.TwoPointFour => Loc.Instance.Get("General_HotspotBand24"),
        HotspotBands.Five => Loc.Instance.Get("General_HotspotBand5"),
        _ => Loc.Instance.Get("General_HotspotBandAuto"),
    };


    /// <summary>
    /// ctor
    /// </summary>
    public ConnectionsViewModel(IAgentConnection connection)
    {
        _connection = connection;
        Loc.Instance.CultureChanged += OnCultureChanged;
    }

    /// <summary>
    /// What the mode adds under the tunnel settings; null on a machine that keeps one tunnel.
    /// </summary>
    public virtual object? TunnelExtras => null;

    /// <summary>
    /// Takes what the agent reports about the tunnel settings, the proxy and the access point.
    /// </summary>
    public virtual void Apply(StatusSnapshot snapshot)
    {
        // Seed the settings without echoing an autosave push back to the agent.
        _suppressSettingPush = true;
        ShowNotifications = snapshot.ShowNotifications;
        MultiServer = snapshot.MultiServer;
        OtherVpn = snapshot.OtherVpn != "off";
        SurviveReboot = snapshot.SurviveReboot;
        PeriodicReconnect = snapshot.PeriodicReconnect;
        ReconnectIntervalSeconds = snapshot.PeriodicReconnectIntervalSeconds;
        SubscriptionAutoRefresh = snapshot.SubscriptionAutoRefresh;
        SubscriptionIntervalHours = snapshot.SubscriptionRefreshIntervalHours;
        ProxyEnabled = snapshot.ProxyEnabled;
        ProxyAnonymous = snapshot.ProxyAnonymous;
        ProxySocksPort = snapshot.ProxySocksPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ProxyHttpPort = snapshot.ProxyHttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ApplyProxyAccounts(snapshot.ProxyCredentials);
        HotspotEnabled = ShareModes.CarriesWifi(snapshot.ShareMode);
        ApplyHotspotFields(snapshot);
        ApplyUpdateSources(snapshot.UpdateSources ?? [], snapshot.UpdateSource);
        _suppressSettingPush = false;
        UpdateSourceErrorText = IpcMessage.TryParse(snapshot.UpdateSourceError, out var faultKey, out var faultArgs)
            ? Loc.Instance.Get(faultKey, faultArgs)
            : snapshot.UpdateSourceError;
        ApplyProxyEndpoints(snapshot);
        ApplyProxyClients(snapshot);
        ProxyErrorText = snapshot.ProxyEnabled ? snapshot.ProxyError : string.Empty;
        HotspotSupported = snapshot.HotspotSupported;
        HotspotReason = snapshot.HotspotReason;
        HotspotRunning = snapshot.HotspotRunning;
        HotspotErrorText = snapshot.HotspotError switch
        {
            HotspotReasons.GatewayPending => Loc.Instance.Get("General_HotspotGatewayPending"),
            HotspotReasons.WindowsActive => Loc.Instance.Get("General_HotspotWindowsActive"),
            _ => snapshot.HotspotError,
        };
        HotspotBandActual = snapshot.HotspotBandActual;
        HotspotClientCount = snapshot.HotspotClients;
        HotspotMaxClients = snapshot.HotspotMaxClients;
    }

    // Lists the sources the agent names and points the pick at the one the check reads; the options are written
    // again only when what they say changed, so an open list does not lose its place on every snapshot.
    private void ApplyUpdateSources(IReadOnlyList<UpdateSourceEntry> sources, string key)
    {
        var labels = sources.Select(UpdateSourceLabel).ToList();
        if (!labels.SequenceEqual(UpdateSourceOptions))
        {
            UpdateSourceOptions.Clear();
            foreach (var label in labels)
            {
                UpdateSourceOptions.Add(label);
            }
        }

        _updateSources = sources;
        HasUpdateSources = sources.Count > 0;
        SelectedUpdateSourceIndex = IndexOfUpdateSource(key);
    }

    private int IndexOfUpdateSource(string key)
    {
        for (var i = 0; i < _updateSources.Count; i++)
        {
            if (string.Equals(_updateSources[i].Key, key, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return _updateSources.Count > 0 ? 0 : -1;
    }

    // The line of a source: the one the last update came from is the default with its address under it, any other
    // says only its address.
    private static UpdateSourceOption UpdateSourceLabel(UpdateSourceEntry entry)
    {
        var address = entry.Address.Length > 0 ? entry.Address : entry.Host;

        return entry.Key == UpdateSources.OriginKey
            ? new UpdateSourceOption(Loc.Instance.Get("Connections_UpdateSourceDefault"), address)
            : new UpdateSourceOption(address, string.Empty);
    }

    partial void OnSelectedUpdateSourceIndexChanged(int value)
    {
        if (!_suppressSettingPush && value >= 0 && value < _updateSources.Count)
        {
            _ = SetSettingAsync(SettingKeys.UpdateSource, _updateSources[value].Key);
        }
    }

    partial void OnProxyEnabledChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.ProxyEnabled, value ? "on" : "off");
        }
    }

    partial void OnProxyAnonymousChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.ProxyAnonymous, value ? "on" : "off");
        }
    }

    partial void OnIsActiveSectionChanged(bool value)
    {
        if (value)
        {
            _ = ProbeWifiAsync();
        }
    }

    partial void OnShareTabChanged(string value)
    {
        if (value == WifiTab)
        {
            _ = ProbeWifiAsync();
        }
    }

    private async Task ProbeWifiAsync()
    {
        if (!OperatingSystem.IsLinux() || !IsActiveSection || !IsWifiTab)
        {
            return;
        }

        try
        {
            var command = new IpcCommand(IpcContract.OpProbeHotspot, []);
            await _connection.SendCommandRawAsync(command).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    partial void OnHotspotEnabledChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.ShareMode, value ? ShareModes.Both : ShareModes.Lan);
        }
    }

    /// <summary>
    /// Sends the edited access point fields to the agent.
    /// </summary>
    [RelayCommand]
    private async Task SaveSection()
    {
        if (!CanSave)
        {
            return;
        }

        var ssid = HotspotSsid;
        var password = HotspotPassword;
        var band = SelectedBandIndex;
        var bandToken = BandToken;
        if (!string.Equals(ssid, _baseHotspotSsid, StringComparison.Ordinal))
        {
            await SetSettingAsync(SettingKeys.HotspotSsid, ssid);
        }

        if (!string.Equals(password, _baseHotspotPassword, StringComparison.Ordinal))
        {
            await SetSettingAsync(SettingKeys.HotspotPassword, password);
        }

        if (band != _baseBandIndex)
        {
            await SetSettingAsync(SettingKeys.HotspotBand, bandToken);
        }

        var hidden = HotspotHidden;
        if (hidden != _baseHotspotHidden)
        {
            await SetSettingAsync(SettingKeys.HotspotHidden, hidden ? "on" : "off");
        }

        _baseHotspotSsid = ssid;
        _baseHotspotPassword = password;
        _baseBandIndex = band;
        _baseHotspotHidden = hidden;
        RaiseHotspotDirty();
    }

    /// <summary>
    /// Returns the access point fields to what the agent holds.
    /// </summary>
    [RelayCommand]
    private void CancelSection()
    {
        HotspotSsid = _baseHotspotSsid;
        HotspotPassword = _baseHotspotPassword;
        SelectedBandIndex = _baseBandIndex;
        HotspotHidden = _baseHotspotHidden;
    }

    /// <summary>
    /// Shows or hides the network password.
    /// </summary>
    [RelayCommand]
    private void ToggleHotspotReveal()
    {
        IsHotspotPasswordRevealed = !IsHotspotPasswordRevealed;
    }

    partial void OnProxySocksPortChanged(string value)
    {
        PushPort(SettingKeys.ProxySocksPort, value);
    }

    partial void OnProxyHttpPortChanged(string value)
    {
        PushPort(SettingKeys.ProxyHttpPort, value);
    }

    // A half-typed port is not a port; the agent keeps the last one until a whole number arrives.
    private void PushPort(string key, string value)
    {
        if (!_suppressSettingPush && SettingKeys.TryParseProxyPort(value, out var port))
        {
            _ = SetSettingAsync(key, port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    /// <summary>
    /// Adds an empty account row for the editor to fill in.
    /// </summary>
    [RelayCommand]
    private void AddProxyAccount()
    {
        ProxyAccounts.Add(NewProxyAccount(string.Empty, string.Empty));
        _accountsTouchedAt = Environment.TickCount64;
        OnPropertyChanged(nameof(ProxyAdmitsNobody));
    }

    /// <summary>
    /// Adds an address-bound account to the editor.
    /// </summary>
    [RelayCommand]
    private void AddProxyIpAccount()
    {
        ProxyAccounts.Add(NewProxyIpAccount(null));
    }

    /// <summary>
    /// Commits the address and password together.
    /// </summary>
    [RelayCommand]
    private void SaveProxyIpAccount(ProxyAccountViewModel row)
    {
        if (!row.IsIpAccount || !ProxyCredentials.TryIpAccount(row.User, row.Password, out var account))
        {
            return;
        }

        if (ProxyAccounts.Any(other => !ReferenceEquals(other, row) && account.Address.Equals(other.SavedIpAccount?.Address)))
        {
            row.IpError = Loc.Instance.Get("General_ProxyIpDuplicate");
            return;
        }

        row.SaveIpAccount(account);
        PushProxyAccounts();
    }

    /// <summary>
    /// Drops one account row.
    /// </summary>
    [RelayCommand]
    private void RemoveProxyAccount(ProxyAccountViewModel account)
    {
        ProxyAccounts.Remove(account);
        PushProxyAccounts();
    }

    /// <summary>
    /// Shows or hides the clients under their count.
    /// </summary>
    [RelayCommand]
    private void ToggleProxyClients()
    {
        IsProxyClientsExpanded = !IsProxyClientsExpanded;
    }

    private ProxyAccountViewModel NewProxyAccount(string user, string password)
    {
        return new ProxyAccountViewModel(user, password, PushProxyAccounts);
    }

    // The whole list travels as one setting, so any edit sends all of it.
    private void PushProxyAccounts()
    {
        _accountsTouchedAt = Environment.TickCount64;
        OnPropertyChanged(nameof(ProxyAdmitsNobody));
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.ProxyCredentials, ComposeProxyAccounts());
        }
    }

    private ProxyAccountViewModel NewProxyIpAccount(ProxyIpAccount? account)
    {
        var address = account?.Address.ToString() ?? string.Empty;
        var password = account?.Password ?? string.Empty;
        return new ProxyAccountViewModel(address, password, PushProxyAccounts, isIpAccount: true, saved: account);
    }

    private string ComposeProxyAccounts()
    {
        var named = ProxyAccounts.Where(row => !row.IsIpAccount).Select(row => new ProxyAccount(row.User, row.Password));
        var addresses = ProxyAccounts.Select(row => row.SavedIpAccount).OfType<ProxyIpAccount>();
        return ProxyCredentials.Compose(named, addresses);
    }

    // The rows are rebuilt only when the agent carries something else, and not while an edit of the last seconds
    // may still be on its way there - a snapshot that crossed it would take the row out from under the caret.
    private void ApplyProxyAccounts(string credentials)
    {
        if (Environment.TickCount64 - _accountsTouchedAt < AccountEditWindowMs
            || string.Equals(ComposeProxyAccounts(), credentials, StringComparison.Ordinal))
        {
            return;
        }

        var ipRows = ProxyAccounts.Where(row => row.IsIpAccount).ToArray();
        ProxyAccounts.Clear();
        foreach (var account in ProxyCredentials.Parse(credentials))
        {
            ProxyAccounts.Add(NewProxyAccount(account.User, account.Password));
        }

        foreach (var account in ProxyCredentials.ParseIpAccounts(credentials).Values)
        {
            var current = ipRows.FirstOrDefault(row => row.SavedIpAccount == account);
            ProxyAccounts.Add(current ?? NewProxyIpAccount(account));
        }

        foreach (var draft in ipRows.Where(row => row.SavedIpAccount is null))
        {
            ProxyAccounts.Add(draft);
        }

        OnPropertyChanged(nameof(ProxyAdmitsNobody));
    }

    // Takes the access point fields the agent holds, leaving an unsaved edit in place.
    private void ApplyHotspotFields(StatusSnapshot snapshot)
    {
        var edited = HotspotDirty;
        _baseHotspotSsid = snapshot.HotspotSsid;
        _baseHotspotPassword = snapshot.HotspotPassword;
        _baseBandIndex = BandIndex(snapshot.HotspotBand);
        _baseHotspotHidden = snapshot.HotspotHidden;
        if (!edited)
        {
            HotspotSsid = _baseHotspotSsid;
            HotspotPassword = _baseHotspotPassword;
            SelectedBandIndex = _baseBandIndex;
            HotspotHidden = _baseHotspotHidden;
        }

        RaiseHotspotDirty();
    }

    // Re-reads the edit state after the baseline moved.
    private void RaiseHotspotDirty()
    {
        OnPropertyChanged(nameof(HotspotDirty));
        OnPropertyChanged(nameof(ShowSaveBar));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(HotspotSwitchEnabled));
        OnPropertyChanged(nameof(HotspotBlocked));
        OnPropertyChanged(nameof(HotspotBlockedText));
    }

    // Where a client points: every address of this machine the neighbours can reach, and loopback only where
    // there is none.
    private void ApplyProxyEndpoints(StatusSnapshot snapshot)
    {
        var rows = new List<ProxyEndpointRow>();
        if (snapshot.ProxyEnabled && snapshot.ProxyError.Length == 0)
        {
            var hosts = snapshot.ProxyAddresses ?? [];
            var places = snapshot.ProxyPlaces ?? [];
            if (hosts.Count == 0)
            {
                hosts = ["127.0.0.1"];
            }

            for (var i = 0; i < hosts.Count; i++)
            {
                var caption = hosts.Count > 1 && i < places.Count ? PlaceCaption(places[i]) : string.Empty;
                rows.Add(new ProxyEndpointRow("SOCKS5", $"{hosts[i]}:{snapshot.ProxySocksPort}", caption));
                rows.Add(new ProxyEndpointRow("HTTP", $"{hosts[i]}:{snapshot.ProxyHttpPort}"));
            }
        }

        HasProxyEndpoints = rows.Count > 0;
        Sync(ProxyEndpoints, rows);
    }

    // The caption of a network the proxy answers in; empty for one nothing is told of.
    private static string PlaceCaption(string place)
    {
        return place switch
        {
            ProxyPlaces.Served => Loc.Instance.Get("General_ProxyPlaceServed"),
            ProxyPlaces.Wifi => Loc.Instance.Get("General_ProxyPlaceWifi"),
            _ => string.Empty,
        };
    }

    private void ApplyProxyClients(StatusSnapshot snapshot)
    {
        var clients = snapshot.ProxyClients ?? [];
        var rows = new List<ProxyClientRow>();
        foreach (var client in clients)
        {
            var count = Loc.Instance.Get("General_ProxyClientConnections", client.Connections);
            var since = client.Since.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var name = client.Name.Length > 0 ? $"{client.Name} · " : string.Empty;
            rows.Add(new ProxyClientRow(client.Address, $"{name}{count} · {since}"));
        }

        ProxyClientCount = clients.Count;
        HasProxyClients = rows.Count > 0;
        Sync(ProxyClients, rows);
    }

    // Replaces the rows only when they differ, so a snapshot every couple of seconds does not blink the list.
    private static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> rows)
    {
        if (target.SequenceEqual(rows))
        {
            return;
        }

        target.Clear();
        foreach (var row in rows)
        {
            target.Add(row);
        }
    }

    partial void OnShowNotificationsChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync("show-notifications", value ? "on" : "off");
        }
    }

    partial void OnMultiServerChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.MultiServer, value ? "on" : "off");
        }
    }

    partial void OnOtherVpnChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.OtherVpn, value ? "on" : "off");
        }
    }

    partial void OnSurviveRebootChanged(bool value)
    {
        SyncBootAutostart(value);
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync("survive-reboot", value ? "on" : "off");
        }
    }

    // Mirrors the resident tray's logon autostart to survive-reboot: with it on the tray comes up at logon so
    // the boot-connected tunnel keeps its icon and controls.
    private void SyncBootAutostart(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
            if (enabled)
            {
                var tray = Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.Windows.Tray.exe");
                run.SetValue("AmneziaGeo", $"\"{tray}\" --autostart");
            }
            else
            {
                run.DeleteValue("AmneziaGeo", false);
            }
        }
        catch (Exception ex)
        {
            _ = LogToAgentAsync($"boot-autostart sync failed: {ex}");
        }
    }

    partial void OnPeriodicReconnectChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync("periodic-reconnect-enabled", value ? "on" : "off");
        }
    }

    partial void OnReconnectIntervalSecondsChanged(int value)
    {
        if (!_suppressSettingPush && value > 0)
        {
            _ = SetSettingAsync("periodic-reconnect-interval-seconds", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    partial void OnSubscriptionAutoRefreshChanged(bool value)
    {
        if (!_suppressSettingPush)
        {
            _ = SetSettingAsync(SettingKeys.SubscriptionAutoRefresh, value ? "on" : "off");
        }
    }

    partial void OnSubscriptionIntervalHoursChanged(int value)
    {
        if (!_suppressSettingPush && value >= SettingKeys.SubscriptionIntervalMinHours && value <= SettingKeys.SubscriptionIntervalMaxHours)
        {
            _ = SetSettingAsync(SettingKeys.SubscriptionRefreshInterval, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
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

    protected async Task SetSettingAsync(string key, string value)
    {
        await _connection.SendCommandAsync(new IpcCommand(IpcContract.OpSetSetting, [key, value]));
    }

    private void OnCultureChanged()
    {
        // Replacing the selected item string resets the index-bound ComboBox to -1; capture and restore it.
        var band = SelectedBandIndex;

        _suppressSettingPush = true;
        try
        {
            if (BandOptions.Count >= 3)
            {
                BandOptions[0] = Loc.Instance.Get("General_HotspotBandAuto");
                BandOptions[1] = Loc.Instance.Get("General_HotspotBand24");
                BandOptions[2] = Loc.Instance.Get("General_HotspotBand5");
            }

            SelectedBandIndex = band;
            var source = SelectedUpdateSourceIndex;
            for (var i = 0; i < UpdateSourceOptions.Count && i < _updateSources.Count; i++)
            {
                UpdateSourceOptions[i] = UpdateSourceLabel(_updateSources[i]);
            }

            SelectedUpdateSourceIndex = source;
        }
        finally
        {
            _suppressSettingPush = false;
        }

        // Re-raise all computed labels on a language change.
        OnPropertyChanged(string.Empty);
    }
}
