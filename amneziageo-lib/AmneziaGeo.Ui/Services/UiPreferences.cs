using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Ui.Services;

/// <summary>
/// Per-user UI preferences persisted in the state database across launches.
/// </summary>
internal sealed class UiPreferences
{
    private const string Scope = "ui";
    private readonly bool _persist;
    private readonly string _storageDirectory;

    internal static string StorageDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmneziaGeo");

    /// <summary>
    /// ctor
    /// </summary>
    public UiPreferences() : this(true)
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    public UiPreferences(bool persist) : this(persist, StorageDirectory)
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal UiPreferences(bool persist, string storageDirectory)
    {
        _persist = persist;
        _storageDirectory = Path.GetFullPath(storageDirectory);
    }

    /// <summary>
    /// Theme: empty = follow the system, otherwise "light" or "dark".
    /// </summary>
    public string Theme { get; set; } = string.Empty;

    /// <summary>
    /// Window width.
    /// </summary>
    public double Width { get; set; } = 987;

    /// <summary>
    /// Window height.
    /// </summary>
    public double Height { get; set; } = 610;

    /// <summary>
    /// Console left, in desktop pixels; NaN follows the default (center).
    /// </summary>
    public double PosX { get; set; } = double.NaN;

    /// <summary>
    /// Console top, in desktop pixels; NaN follows the default (center).
    /// </summary>
    public double PosY { get; set; } = double.NaN;

    /// <summary>
    /// Whether the console was maximized.
    /// </summary>
    public bool Maximized { get; set; }

    /// <summary>
    /// The selected settings section.
    /// </summary>
    public string SettingsSection { get; set; } = "config";

    /// <summary>
    /// The UI language token; empty follows the system language.
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// The last active config name.
    /// </summary>
    public string LastConfig { get; set; } = string.Empty;

    /// <summary>
    /// Id of the routing list active last; 0 when none has been.
    /// </summary>
    public long LastRoutingList { get; set; }

    /// <summary>
    /// Whether the home button leads to the system always-on screen instead of dialling.
    /// </summary>
    public bool AlwaysOnMode { get; set; }

    /// <summary>
    /// Whether routing lists that send every app or all UDP through the VPN carry their warning.
    /// </summary>
    public bool RoutingWarnings { get; set; } = true;

    public bool ShowHomeRouting { get; set; } = true;

    public bool ShowHomeProxy { get; set; } = true;

    /// <summary>
    /// Регионы наборов, коды через запятую.
    /// </summary>
    public string PresetRegions { get; set; } = string.Empty;

    /// <summary>
    /// Регион, определённый устройством.
    /// </summary>
    public string RegionAuto { get; set; } = string.Empty;

    /// <summary>
    /// The update version whose banner has already been offered; empty until the first one.
    /// </summary>
    public string ShownUpdateVersion { get; set; } = string.Empty;

    public string DismissedReadyUpdateVersion { get; set; } = string.Empty;

    /// <summary>
    /// Subscription revisions whose update the home screen skipped, a name and a revision per line.
    /// </summary>
    public string SkippedConfigUpdates { get; set; } = string.Empty;

    /// <summary>
    /// The update source with a hidden home screen warning.
    /// </summary>
    public string MuteUpdateFaultSource { get; set; } = string.Empty;

    /// <summary>
    /// Speed service the send leg of a probe uploads to; empty measures against the built-in one.
    /// </summary>
    public string ProbeUploadUrl { get; set; } = string.Empty;

    /// <summary>
    /// Path a probe is measured over: auto, tunnel or bypass.
    /// </summary>
    public string ProbePath { get; set; } = ProbePaths.Auto;

    /// <summary>
    /// Версия принятых условий; 0, пока их не принимали.
    /// </summary>
    public int AcceptedTerms { get; set; }

    /// <summary>
    /// День принятия условий, yyyy-MM-dd.
    /// </summary>
    public string AcceptedTermsOn { get; set; } = string.Empty;

    public IReadOnlyList<ProxyReference> ProxyCardOrder { get; set; } = [];

    internal string DbPath => Path.Combine(_storageDirectory, "state.db");

    internal string LegacyFilePath => Path.Combine(_storageDirectory, "ui-prefs.json");

    internal string LegacyMarkerPath => Path.Combine(_storageDirectory, "tray-lang");

    /// <summary>
    /// Loads the saved preferences, or defaults when absent.
    /// </summary>
    public static UiPreferences Load() => Load(StorageDirectory);

    internal static UiPreferences Load(string storageDirectory)
    {
        var prefs = new UiPreferences(true, storageDirectory);
        try
        {
            Directory.CreateDirectory(storageDirectory);
            var store = new LocalKeyValueStore(prefs.DbPath);
            var values = store.Load(Scope);
            if (values.Count == 0 && prefs.TryImportLegacy(store))
            {
                return prefs;
            }

            return FromValues(values, prefs);
        }
        catch
        {
            return prefs;
        }
    }

    /// <summary>
    /// Writes the preferences back.
    /// </summary>
    public void Save()
    {
        if (!_persist)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DbPath)!);
            new LocalKeyValueStore(DbPath).Save(Scope, ToValues());

            // Left over from when the tray read the language from a file instead of the store.
            TryDelete(LegacyMarkerPath);
        }
        catch
        {
        }
    }

    private Dictionary<string, string> ToValues()
    {
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["theme"] = Theme,
            ["width"] = Width.ToString(CultureInfo.InvariantCulture),
            ["height"] = Height.ToString(CultureInfo.InvariantCulture),
            ["pos-x"] = PosX.ToString(CultureInfo.InvariantCulture),
            ["pos-y"] = PosY.ToString(CultureInfo.InvariantCulture),
            ["maximized"] = Maximized ? "1" : "0",
            ["settings-section"] = SettingsSection,
            ["language"] = Language,
            ["last-config"] = LastConfig,
            ["last-routing-list"] = LastRoutingList.ToString(CultureInfo.InvariantCulture),
            ["always-on-mode"] = AlwaysOnMode ? "1" : "0",
            ["routing-warnings"] = RoutingWarnings ? "1" : "0",
            ["show-home-routing"] = ShowHomeRouting ? "1" : "0",
            ["show-home-proxy"] = ShowHomeProxy ? "1" : "0",
            ["proxy-card-order"] = JsonSerializer.Serialize(ProxyCardOrder, IpcJson.Options),
            ["preset-regions"] = PresetRegions,
            ["region-auto"] = RegionAuto,
            ["shown-update"] = ShownUpdateVersion,
            ["dismissed-ready-update"] = DismissedReadyUpdateVersion,
            ["skipped-config-updates"] = SkippedConfigUpdates,
            ["mute-update-fault"] = MuteUpdateFaultSource,
            ["probe-upload"] = ProbeUploadUrl,
            ["probe-path"] = ProbePath,
            ["accepted-terms"] = AcceptedTerms.ToString(CultureInfo.InvariantCulture),
            ["accepted-terms-on"] = AcceptedTermsOn,
        };
    }

    private static UiPreferences FromValues(IReadOnlyDictionary<string, string> values, UiPreferences prefs)
    {
        if (values.TryGetValue("theme", out var theme))
        {
            prefs.Theme = theme;
        }

        if (values.TryGetValue("width", out var width) && double.TryParse(width, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && w > 0)
        {
            prefs.Width = w;
        }

        if (values.TryGetValue("height", out var height) && double.TryParse(height, NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h > 0)
        {
            prefs.Height = h;
        }

        if (values.TryGetValue("pos-x", out var posX) && double.TryParse(posX, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
        {
            prefs.PosX = px;
        }

        if (values.TryGetValue("pos-y", out var posY) && double.TryParse(posY, NumberStyles.Float, CultureInfo.InvariantCulture, out var py))
        {
            prefs.PosY = py;
        }

        if (values.TryGetValue("maximized", out var maximized))
        {
            prefs.Maximized = maximized == "1";
        }

        if (values.TryGetValue("preset-regions", out var presetRegions))
        {
            prefs.PresetRegions = presetRegions;
        }

        if (values.TryGetValue("region-auto", out var regionAuto))
        {
            prefs.RegionAuto = regionAuto;
        }

        if (values.TryGetValue("always-on-mode", out var alwaysOn))
        {
            prefs.AlwaysOnMode = alwaysOn == "1";
        }

        if (values.TryGetValue("routing-warnings", out var warnings))
        {
            prefs.RoutingWarnings = warnings != "0";
        }

        if (values.TryGetValue("show-home-routing", out var showHomeRouting))
        {
            prefs.ShowHomeRouting = showHomeRouting != "0";
        }

        if (values.TryGetValue("show-home-proxy", out var showHomeProxy))
        {
            prefs.ShowHomeProxy = showHomeProxy != "0";
        }

        if (values.TryGetValue("proxy-card-order", out var proxyCardOrder))
        {
            try
            {
                prefs.ProxyCardOrder = JsonSerializer.Deserialize<ProxyReference[]>(proxyCardOrder, IpcJson.Options)?
                    .Where(reference => reference is { Source.Length: > 0, Id.Length: > 0 }).Distinct().ToArray() ?? [];
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Trace.TraceWarning("{0}", ex);
            }
        }

        if (values.TryGetValue("settings-section", out var section) && !string.IsNullOrEmpty(section))
        {
            prefs.SettingsSection = section;
        }

        if (values.TryGetValue("language", out var language))
        {
            prefs.Language = language;
        }

        if (values.TryGetValue("shown-update", out var shownUpdate))
        {
            prefs.ShownUpdateVersion = shownUpdate;
        }

        if (values.TryGetValue("dismissed-ready-update", out var dismissedReadyUpdate))
        {
            prefs.DismissedReadyUpdateVersion = dismissedReadyUpdate;
        }

        if (values.TryGetValue("skipped-config-updates", out var skippedUpdates))
        {
            prefs.SkippedConfigUpdates = skippedUpdates;
        }

        if (values.TryGetValue("mute-update-fault", out var mutedFault))
        {
            prefs.MuteUpdateFaultSource = mutedFault;
        }

        if (values.TryGetValue("last-config", out var lastConfig))
        {
            prefs.LastConfig = lastConfig;
        }

        if (values.TryGetValue("probe-upload", out var probeUpload))
        {
            prefs.ProbeUploadUrl = probeUpload;
        }

        if (values.TryGetValue("probe-path", out var probePath) && IsProbePath(probePath))
        {
            prefs.ProbePath = probePath;
        }

        if (values.TryGetValue("last-routing-list", out var lastList)
            && long.TryParse(lastList, NumberStyles.Integer, CultureInfo.InvariantCulture, out var listId))
        {
            prefs.LastRoutingList = listId;
        }

        if (values.TryGetValue("accepted-terms", out var acceptedTerms)
            && int.TryParse(acceptedTerms, NumberStyles.Integer, CultureInfo.InvariantCulture, out var termsVersion))
        {
            prefs.AcceptedTerms = termsVersion;
        }

        if (values.TryGetValue("accepted-terms-on", out var acceptedOn))
        {
            prefs.AcceptedTermsOn = acceptedOn;
        }

        return prefs;
    }

    // Paths a probe is measured over; anything else in the store falls back to the default.
    private static bool IsProbePath(string value)
    {
        return value is ProbePaths.Auto or ProbePaths.Tunnel or ProbePaths.Bypass;
    }

    // One-time import of the pre-DB ui-prefs.json, then delete it so the settings folder is left clean.
    private bool TryImportLegacy(LocalKeyValueStore store)
    {
        var path = LegacyFilePath;
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var legacy = JsonSerializer.Deserialize<LegacyPrefs>(File.ReadAllText(path));
            if (legacy is null)
            {
                return false;
            }

            Theme = ResolveTheme(legacy);
            Width = legacy.Width > 0 ? legacy.Width : Width;
            Height = legacy.Height > 0 ? legacy.Height : Height;
            SettingsSection = string.IsNullOrEmpty(legacy.SettingsSection) ? SettingsSection : legacy.SettingsSection;
            Language = legacy.Language ?? string.Empty;

            store.Save(Scope, ToValues());
            TryDelete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveTheme(LegacyPrefs legacy)
    {
        if (!string.IsNullOrEmpty(legacy.Theme))
        {
            return legacy.Theme;
        }

        return legacy.IsDark switch
        {
            true => "dark",
            false => "light",
            null => string.Empty,
        };
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    private sealed class LegacyPrefs
    {
        public string? Theme { get; set; }

        [JsonPropertyName("IsDark")]
        public bool? IsDark { get; set; }

        public double Width { get; set; }

        public double Height { get; set; }

        public string? SettingsSection { get; set; }

        public string? Language { get; set; }

        public string? LastProfile { get; set; }
    }
}
