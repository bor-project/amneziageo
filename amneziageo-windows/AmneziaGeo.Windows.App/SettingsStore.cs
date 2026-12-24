using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Loads and persists application settings as key/value rows in the state store.
/// </summary>
internal sealed class SettingsStore(IStateStore store)
{
    private const string GeoAutoCheckKey = "geo-auto-check";
    private const string GeoIntervalKey = "geo-check-interval-hours";
    private static readonly AppSettings Defaults = new();

    internal static bool IsGeoScheduleSetting(string key) => key is GeoAutoCheckKey or GeoIntervalKey;

    internal async Task<(bool Enabled, int Hours)> GeoScheduleAsync(CancellationToken ct)
    {
        var enabled = await ReadFlagAsync(GeoAutoCheckKey, Defaults.GeoAutoCheck, ct).ConfigureAwait(false);
        if (!enabled)
        {
            return (false, Defaults.GeoCheckIntervalHours);
        }

        var value = await store.GetSettingAsync(GeoIntervalKey, ct).ConfigureAwait(false);
        var hours = int.TryParse(value, out var saved) ? saved : Defaults.GeoCheckIntervalHours;
        return (true, hours);
    }

    public Task<bool> MultiServerAsync(CancellationToken ct) =>
        ReadFlagAsync(AmneziaGeo.Ipc.SettingKeys.MultiServer, Defaults.MultiServer, ct);

    public Task<bool> ProxyEnabledAsync(CancellationToken ct) =>
        ReadFlagAsync(AmneziaGeo.Ipc.SettingKeys.ProxyEnabled, Defaults.ProxyEnabled, ct);

    public async Task<bool> HotspotEnabledAsync(CancellationToken ct)
    {
        var mode = await store.GetSettingAsync(AmneziaGeo.Ipc.SettingKeys.ShareMode, ct).ConfigureAwait(false);
        return AmneziaGeo.Ipc.ShareModes.CarriesWifi(mode);
    }

    public Task<bool> SubscriptionAutoRefreshAsync(CancellationToken ct) =>
        ReadFlagAsync(AmneziaGeo.Ipc.SettingKeys.SubscriptionAutoRefresh, Defaults.SubscriptionAutoRefresh, ct);

    public async Task<int> SubscriptionRefreshIntervalAsync(CancellationToken ct)
    {
        var value = await store.GetSettingAsync(AmneziaGeo.Ipc.SettingKeys.SubscriptionRefreshInterval, ct).ConfigureAwait(false);
        return int.TryParse(value, out var hours) ? hours : Defaults.SubscriptionRefreshIntervalHours;
    }

    private async Task<bool> ReadFlagAsync(string key, bool fallback, CancellationToken ct)
    {
        var value = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        return value is not null && TryParseBool(value, out var enabled) ? enabled : fallback;
    }

    /// <summary>
    /// Loads all settings, falling back to defaults for absent or invalid values.
    /// </summary>
    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        var defaults = Defaults;
        var values = await store.GetSettingsAsync(ct).ConfigureAwait(false);
        var channel = ReadChannel(values, defaults.UpdateChannel);
        var keptTest = ReadBool(values, TestUpdateFeed.AvailableSetting, false);
        var testAvailable = UpdateChannels.TestAvailable(AppSettings.ReleaseChannel, channel, keptTest);
        if (testAvailable && !keptTest)
        {
            await store.SetSettingAsync(TestUpdateFeed.AvailableSetting, "true", ct).ConfigureAwait(false);
        }

        return new AppSettings
        {
            RouteTtlSeconds = ReadInt(values, AppSettings.RouteTtlKey, defaults.RouteTtlSeconds),
            ConnectTimeoutSeconds = ReadInt(values, "connect-timeout-seconds", defaults.ConnectTimeoutSeconds),
            DeadThresholdSeconds = ReadInt(values, "dead-threshold-seconds", defaults.DeadThresholdSeconds),
            DnsTransport = AmneziaGeo.Ipc.DnsTransports.Of(ReadText(values, AmneziaGeo.Ipc.SettingKeys.DnsTransport, defaults.DnsTransport)),
            LocalDoh = AmneziaGeo.Ipc.LocalDohModes.Of(ReadText(values, AmneziaGeo.Ipc.SettingKeys.LocalDoh, defaults.LocalDoh)),
            // Update URL is baked into the build; a stale persisted row must not shadow it.
            UpdateUrl = defaults.UpdateUrl,
            GeoAutoCheck = ReadBool(values, GeoAutoCheckKey, defaults.GeoAutoCheck),
            GeoCheckIntervalHours = ReadInt(values, GeoIntervalKey, defaults.GeoCheckIntervalHours),
            GeoCacheValidityHours = ReadInt(values, "geo-cache-validity-hours", defaults.GeoCacheValidityHours),
            TunnelAllUdp = ReadBool(values, "tunnel-all-udp", defaults.TunnelAllUdp),
            LogLevel = ReadLogLevel(values, defaults.LogLevel),
            RouteLog = ReadBool(values, RouteLog.SettingKey, defaults.RouteLog),
            SurviveReboot = ReadBool(values, "survive-reboot", defaults.SurviveReboot),
            PeriodicReconnect = ReadBool(values, "periodic-reconnect-enabled", defaults.PeriodicReconnect),
            PeriodicReconnectIntervalSeconds = ReadInt(values, "periodic-reconnect-interval-seconds", defaults.PeriodicReconnectIntervalSeconds),
            ShowNotifications = ReadBool(values, "show-notifications", defaults.ShowNotifications),
            SubscriptionAutoRefresh = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.SubscriptionAutoRefresh, defaults.SubscriptionAutoRefresh),
            SubscriptionRefreshIntervalHours = ReadInt(values, AmneziaGeo.Ipc.SettingKeys.SubscriptionRefreshInterval, defaults.SubscriptionRefreshIntervalHours),
            UpdateChannel = channel,
            TestUpdateAvailable = testAvailable,
            TestUpdateUrl = TestUpdateFeed.BaseUrl(values.GetValueOrDefault(AmneziaGeo.Ipc.SettingKeys.TestUpdateUrl)) ?? defaults.TestUpdateUrl,
            UpdateSource = AmneziaGeo.Decl.UpdateSources.Choice(ReadText(values, AmneziaGeo.Ipc.SettingKeys.UpdateSource, string.Empty)) ?? string.Empty,
            UpdateOrigin = AmneziaGeo.Decl.UpdateOrigin.Read(ReadText(values, AmneziaGeo.Decl.UpdateSources.OriginSetting, string.Empty)) ?? defaults.UpdateOrigin,
            UpdateHanded = AmneziaGeo.Decl.UpdateOrigin.Read(ReadText(values, AmneziaGeo.Decl.UpdateSources.HandedSetting, string.Empty)),
            MultiServer = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.MultiServer, defaults.MultiServer),
            OtherVpn = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.OtherVpn, defaults.OtherVpn),
            BalanceIntervalSeconds = Math.Clamp(ReadInt(values, "balance-interval-seconds", defaults.BalanceIntervalSeconds), 5, 3600),
            BalanceStrikes = Math.Clamp(ReadInt(values, "balance-strikes", defaults.BalanceStrikes), 1, 10),
            BalanceMarginPercent = Math.Clamp(ReadInt(values, "balance-margin-percent", defaults.BalanceMarginPercent), 1, 100),
            ProxyEnabled = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.ProxyEnabled, defaults.ProxyEnabled),
            ProxySocksPort = ReadInt(values, AmneziaGeo.Ipc.SettingKeys.ProxySocksPort, defaults.ProxySocksPort),
            ProxyHttpPort = ReadInt(values, AmneziaGeo.Ipc.SettingKeys.ProxyHttpPort, defaults.ProxyHttpPort),
            ProxyAnonymous = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.ProxyAnonymous, defaults.ProxyAnonymous),
            ProxyCredentials = ReadCredentials(values, defaults.ProxyCredentials),
            ShareMode = AmneziaGeo.Ipc.ShareModes.Of(ReadText(values, AmneziaGeo.Ipc.SettingKeys.ShareMode, defaults.ShareMode)),
            ShareEthernet = ReadBool(values, AmneziaGeo.Ipc.SettingKeys.ShareEthernet, defaults.ShareEthernet),
            HotspotSsid = ReadText(values, AmneziaGeo.Ipc.SettingKeys.HotspotSsid, defaults.HotspotSsid),
            HotspotPassword = ReadText(values, AmneziaGeo.Ipc.SettingKeys.HotspotPassword, defaults.HotspotPassword),
            HotspotBand = AmneziaGeo.Ipc.HotspotBands.Of(ReadText(values, AmneziaGeo.Ipc.SettingKeys.HotspotBand, defaults.HotspotBand)),
        };
    }

    // The single user/password pair became a list; a pair left over from an earlier version becomes its first account.
    private static string ReadCredentials(IReadOnlyDictionary<string, string> values, string fallback)
    {
        var stored = ReadText(values, AmneziaGeo.Ipc.SettingKeys.ProxyCredentials, string.Empty);
        if (stored.Length > 0)
        {
            return stored;
        }

        var user = ReadText(values, AmneziaGeo.Ipc.SettingKeys.ProxyUser, string.Empty).Trim();
        return user.Length > 0
            ? $"{user}:{ReadText(values, AmneziaGeo.Ipc.SettingKeys.ProxyPassword, string.Empty)}"
            : fallback;
    }

    /// <summary>
    /// Sets a known setting, returning false for an unknown key or an invalid value. Integer settings
    /// must be positive; boolean settings accept true/false/on/off/1/0/yes/no.
    /// </summary>
    public async Task<bool> SetAsync(string key, string value, CancellationToken ct = default)
    {
        if (key == AppSettings.RouteTtlKey)
        {
            // One rule for the editor and the store: a lifetime the UI accepts is one this persists.
            if (!AmneziaGeo.Ipc.SettingKeys.TryParseRouteTtl(value, out var ttl))
            {
                return false;
            }

            await store.SetSettingAsync(key, ttl.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.SubscriptionRefreshInterval)
        {
            if (!AmneziaGeo.Ipc.SettingKeys.TryParseSubscriptionInterval(value, out var hours))
            {
                return false;
            }

            await store.SetSettingAsync(key, hours.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            return true;
        }
        if (ProxyPortKeys.Contains(key))
        {
            if (!AmneziaGeo.Ipc.SettingKeys.TryParseProxyPort(value, out var port))
            {
                return false;
            }

            await store.SetSettingAsync(key, port.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.ShareMode)
        {
            if (!AmneziaGeo.Ipc.ShareModes.IsKnown(value))
            {
                return false;
            }

            await store.SetSettingAsync(key, AmneziaGeo.Ipc.ShareModes.Of(value), ct);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.UpdateChannel)
        {
            var channel = AmneziaGeo.Decl.UpdateChannels.Of(value, string.Empty);
            if (channel.Length == 0)
            {
                return false;
            }

            if (channel == UpdateChannels.Test)
            {
                await store.SetSettingAsync(TestUpdateFeed.AvailableSetting, "true", ct).ConfigureAwait(false);
            }

            await store.SetSettingAsync(key, channel, ct).ConfigureAwait(false);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.TestUpdateUrl)
        {
            if (TestUpdateFeed.BaseUrl(value) is not { } testUrl)
            {
                return false;
            }

            await store.SetSettingAsync(key, testUrl, ct).ConfigureAwait(false);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.UpdateSource)
        {
            if (AmneziaGeo.Decl.UpdateSources.Choice(value) is not { } choice)
            {
                return false;
            }

            await store.SetSettingAsync(key, choice, ct);
            return true;
        }

        // The switch of the prereleases stands for the channel it picks.
        if (key == "allow-prerelease")
        {
            if (!TryParseBool(value, out var prerelease))
            {
                return false;
            }

            await store.SetSettingAsync(AmneziaGeo.Ipc.SettingKeys.UpdateChannel, AmneziaGeo.Decl.UpdateChannels.Of(prerelease), ct);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.HotspotBand)
        {
            if (!AmneziaGeo.Ipc.HotspotBands.IsKnown(value))
            {
                return false;
            }

            await store.SetSettingAsync(key, AmneziaGeo.Ipc.HotspotBands.Of(value), ct);
            return true;
        }

        // The name and the password of the access point are stored as they came: a trim would take a space
        // the user meant out of a password. An empty value clears the setting and drops the point.
        if (key == AmneziaGeo.Ipc.SettingKeys.HotspotSsid)
        {
            if (value.Length > 0 && !AmneziaGeo.Ipc.SettingKeys.IsValidHotspotSsid(value))
            {
                return false;
            }

            await store.SetSettingAsync(key, value, ct);
            return true;
        }

        if (key == AmneziaGeo.Ipc.SettingKeys.HotspotPassword)
        {
            if (value.Length > 0 && !AmneziaGeo.Ipc.SettingKeys.IsValidHotspotPassword(value))
            {
                return false;
            }

            await store.SetSettingAsync(key, value, ct);
            return true;
        }

        if (IntKeys.Contains(key))
        {
            // Zero is a real setting only where it means "hold nothing"; elsewhere it would stall a loop.
            var floor = ZeroableIntKeys.Contains(key) ? 0 : 1;
            if (!int.TryParse(value, out var parsed) || parsed < floor)
            {
                return false;
            }

            await store.SetSettingAsync(key, parsed.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
            return true;
        }

        if (BoolKeys.Contains(key))
        {
            if (!TryParseBool(value, out var flag))
            {
                return false;
            }

            await store.SetSettingAsync(key, flag ? "true" : "false", ct);
            return true;
        }

        if (TokenKeys.Contains(key))
        {
            var token = value.Trim().ToLowerInvariant();
            var known = key == AmneziaGeo.Ipc.SettingKeys.DnsTransport
                ? AmneziaGeo.Ipc.DnsTransports.IsKnown(token)
                : AmneziaGeo.Ipc.LocalDohModes.IsKnown(token);
            if (!known)
            {
                return false;
            }

            await store.SetSettingAsync(key, token, ct);
            return true;
        }

        if (StringKeys.Contains(key))
        {
            var trimmed = value.Trim();
            // Log level accepts only the exposed tokens; a bad value is rejected, stored lowercase.
            if (key == LogLevelWatcher.SettingKey)
            {
                var token = trimmed.ToLowerInvariant();
                if (!LogLevelController.IsValid(token))
                {
                    return false;
                }

                await store.SetSettingAsync(key, token, ct);
                return true;
            }

            // Free-form string settings; an empty value clears it.
            await store.SetSettingAsync(key, trimmed, ct);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Returns the known setting keys.
    /// </summary>
    public static IReadOnlyList<string> Keys()
    {
        return [.. IntKeys, .. ProxyPortKeys, .. BoolKeys, .. StringKeys, .. TokenKeys, .. ShareKeys, .. UpdateKeys, AmneziaGeo.Ipc.SettingKeys.SubscriptionRefreshInterval];
    }

    /// <summary>
    /// Records where the installed copy came from and the source that handed the last setup to the installer.
    /// </summary>
    public async Task SetOriginAsync(AmneziaGeo.Decl.UpdateOrigin origin, AmneziaGeo.Decl.UpdateOrigin? handed, CancellationToken ct = default)
    {
        await store.SetSettingAsync(AmneziaGeo.Decl.UpdateSources.OriginSetting, origin.Write(), ct);
        await store.SetSettingAsync(AmneziaGeo.Decl.UpdateSources.HandedSetting, handed?.Write() ?? string.Empty, ct);
    }

    /// <summary>
    /// The settings of the update source the agent keeps itself, apart from the ones the UI sets.
    /// </summary>
    public static IReadOnlyList<string> OriginKeys { get; } =
        [AmneziaGeo.Decl.UpdateSources.OriginSetting, AmneziaGeo.Decl.UpdateSources.HandedSetting];

    // The channel and the source of the releases, each with a rule of its own.
    private static readonly string[] UpdateKeys =
        [AmneziaGeo.Ipc.SettingKeys.UpdateChannel, AmneziaGeo.Ipc.SettingKeys.UpdateSource, AmneziaGeo.Ipc.SettingKeys.TestUpdateUrl];

    private static readonly string[] IntKeys =
        [AppSettings.RouteTtlKey, "connect-timeout-seconds", "dead-threshold-seconds", GeoIntervalKey, "geo-cache-validity-hours", "periodic-reconnect-interval-seconds", "balance-interval-seconds", "balance-strikes", "balance-margin-percent"];

    // Integer settings that accept 0.
    private static readonly string[] ZeroableIntKeys = [AppSettings.RouteTtlKey];

    // Listening ports, which take their own range instead of the positive-integer rule.
    private static readonly string[] ProxyPortKeys =
        [AmneziaGeo.Ipc.SettingKeys.ProxySocksPort, AmneziaGeo.Ipc.SettingKeys.ProxyHttpPort];

    private static readonly string[] BoolKeys = [GeoAutoCheckKey, "tunnel-all-udp", RouteLog.SettingKey, "survive-reboot", "periodic-reconnect-enabled", "show-notifications", "allow-prerelease", AmneziaGeo.Ipc.SettingKeys.SubscriptionAutoRefresh, AmneziaGeo.Ipc.SettingKeys.ProxyEnabled, AmneziaGeo.Ipc.SettingKeys.ProxyAnonymous, AmneziaGeo.Ipc.SettingKeys.ShareEthernet, AmneziaGeo.Ipc.SettingKeys.MultiServer, AmneziaGeo.Ipc.SettingKeys.OtherVpn];

    // Sharing settings, each with a rule of its own.
    private static readonly string[] ShareKeys =
        [AmneziaGeo.Ipc.SettingKeys.ShareMode, AmneziaGeo.Ipc.SettingKeys.HotspotSsid, AmneziaGeo.Ipc.SettingKeys.HotspotPassword, AmneziaGeo.Ipc.SettingKeys.HotspotBand];

    // Validated string settings; log-level is constrained to verbosity tokens.
    private static readonly string[] StringKeys = [LogLevelWatcher.SettingKey, AmneziaGeo.Ipc.SettingKeys.ProxyCredentials];

    // Settings that take one token out of a fixed set.
    private static readonly string[] TokenKeys = [AmneziaGeo.Ipc.SettingKeys.DnsTransport, AmneziaGeo.Ipc.SettingKeys.LocalDoh];

    private static int ReadInt(IReadOnlyDictionary<string, string> values, string key, int fallback)
        => values.TryGetValue(key, out var value) && int.TryParse(value, out var parsed) ? parsed : fallback;

    private static bool ReadBool(IReadOnlyDictionary<string, string> values, string key, bool fallback)
        => values.TryGetValue(key, out var value) && TryParseBool(value, out var parsed) ? parsed : fallback;

    private static string ReadText(IReadOnlyDictionary<string, string> values, string key, string fallback)
        => values.TryGetValue(key, out var value) ? value : fallback;

    // The channel picked by hand; the switch of the prereleases stands for the channel it picked.
    private static string ReadChannel(IReadOnlyDictionary<string, string> values, string fallback)
        => AmneziaGeo.Decl.UpdateChannels.Of(
            ReadText(values, AmneziaGeo.Ipc.SettingKeys.UpdateChannel, string.Empty),
            values.TryGetValue("allow-prerelease", out var value) && TryParseBool(value, out var prerelease)
                ? AmneziaGeo.Decl.UpdateChannels.Of(prerelease)
                : fallback);

    private static string ReadLogLevel(IReadOnlyDictionary<string, string> values, string fallback)
        => values.TryGetValue(LogLevelWatcher.SettingKey, out var value) && LogLevelController.IsValid(value) ? value : fallback;

    internal static bool TryParseBool(string value, out bool result)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "true" or "on" or "1" or "yes":
                result = true;
                return true;
            case "false" or "off" or "0" or "no":
                result = false;
                return true;
            default:
                result = false;
                return false;
        }
    }
}
