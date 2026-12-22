using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AmneziaGeo.Decl;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// Готовый набор правил: чем заполнить корзины и куда направить остальной трафик.
/// </summary>
internal sealed record RoutingPreset(
    string Key,
    string[] Proxy,
    string[] Direct,
    bool UseGlobalProxy,
    bool AllUdp,
    bool LocalSubnets,
    bool NeedsCountry);

/// <summary>
/// Наборы, предлагаемые при создании списка.
/// </summary>
internal static class RoutingPresets
{
    /// <summary>
    /// Наборы в порядке показа: сверху точечный, снизу самый грубый.
    /// </summary>
    public static readonly RoutingPreset[] All =
    [
        new(
            "Apps",
            RoutingDefaults.UnavailableApps,
            [],
            false,
            false,
            false,
            false),
        new(
            "Closed",
            RoutingDefaults.Unavailable,
            [],
            false,
            false,
            false,
            false),
        new(
            "AllButLocal",
            [],
            ["geoip:{0}"],
            true,
            false,
            true,
            true),
        new(
            "Everything",
            [],
            [],
            true,
            false,
            true,
            false),
    ];

    /// <summary>
    /// Наборы режима в порядке показа.
    /// </summary>
    public static IEnumerable<RoutingPreset> Of(bool full) => All.Where(preset => preset.UseGlobalProxy == full);

    /// <summary>
    /// Выбирает начальный набор для устройства в текущем режиме.
    /// </summary>
    public static RoutingTemplateItemViewModel? DefaultFor(
        IReadOnlyList<RoutingTemplateItemViewModel> templates,
        bool android)
    {
        var key = android ? "Apps" : "Closed";
        return templates.FirstOrDefault(row => row.Preset?.Key == key)
            ?? templates.FirstOrDefault(row => row.Preset is not null);
    }

    /// <summary>
    /// Страна устройства, без запроса разрешений.
    /// </summary>
    public static string CurrentCountry()
    {
        var region = CurrentRegion();
        return region.Length == 0 ? CountryOfLanguage() : region;
    }

    /// <summary>
    /// Разворачивает шаблоны правил по выбранным регионам.
    /// </summary>
    public static IReadOnlyList<string> Rules(string[] templates, IReadOnlyList<string> regions)
    {
        var rules = new List<string>();
        foreach (var template in templates)
        {
            if (!template.Contains("{0}", StringComparison.Ordinal))
            {
                rules.Add(template);
                continue;
            }

            foreach (var region in regions)
            {
                rules.Add(string.Format(CultureInfo.InvariantCulture, template, region));
            }
        }

        return rules;
    }

    /// <summary>
    /// Имя региона латиницей: шрифт приложения несёт её на любом устройстве.
    /// </summary>
    public static string RegionName(string code) => Region(code)?.EnglishName ?? code;

    /// <summary>
    /// Имя региона на его собственном языке, для поиска.
    /// </summary>
    public static string RegionNativeName(string code) => Region(code)?.DisplayName ?? code;

    private static RegionInfo? Region(string code)
    {
        if (code.Length != 2)
        {
            return null;
        }

        try
        {
            return new RegionInfo(code);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string CurrentRegion()
    {
        try
        {
            return RegionInfo.CurrentRegion.TwoLetterISORegionName.ToLowerInvariant();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string CountryOfLanguage()
    {
        try
        {
            return CultureInfo.CurrentUICulture.TwoLetterISOLanguageName switch
            {
                "ru" => "ru",
                "be" => "by",
                "kk" => "kz",
                "uz" => "uz",
                "az" => "az",
                "tr" => "tr",
                "fa" => "ir",
                "zh" => "cn",
                "vi" => "vn",
                "id" => "id",
                "ur" => "pk",
                "my" => "mm",
                "tk" => "tm",
                _ => string.Empty,
            };
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Строка списка шаблонов: готовый набор, свои правила или импорт.
/// </summary>
internal sealed class RoutingTemplateItemViewModel
{
    private readonly string _nameKey;
    private readonly string _hintKey;

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingTemplateItemViewModel(RoutingPreset preset)
    {
        Preset = preset;
        Method = RoutingImportMethod.Presets;
        _nameKey = $"Preset_{preset.Key}Name";
        _hintKey = $"Preset_{preset.Key}Hint";
    }

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingTemplateItemViewModel(RoutingImportMethod method)
    {
        Method = method;
        var key = method == RoutingImportMethod.Manual ? "Main_MethodManual" : "Main_MethodImport";
        _nameKey = $"{key}Title";
        _hintKey = $"{key}Hint";
    }

    /// <summary>
    /// Набор, стоящий за строкой.
    /// </summary>
    public RoutingPreset? Preset { get; }

    /// <summary>
    /// Способ, которым строка заводит список.
    /// </summary>
    public RoutingImportMethod Method { get; }

    /// <summary>
    /// Имя строки; у набора оно же имя создаваемого списка.
    /// </summary>
    public string Name => Loc.Instance.Get(_nameKey);

    /// <summary>
    /// Что даёт строка.
    /// </summary>
    public string Hint => Loc.Instance.Get(_hintKey);

    /// <summary>
    /// Та же ли это строка: тот же способ и тот же набор.
    /// </summary>
    public bool Matches(RoutingTemplateItemViewModel? other) =>
        other is not null
        && Method == other.Method
        && string.Equals(Preset?.Key, other.Preset?.Key, StringComparison.Ordinal);
}

/// <summary>
/// Строка региона на экране выбора.
/// </summary>
internal sealed partial class RegionItemViewModel : ObservableObject
{
    private readonly Action<RegionItemViewModel> _toggled;

    /// <summary>
    /// ctor
    /// </summary>
    public RegionItemViewModel(string code, bool isPicked, Action<RegionItemViewModel> toggled)
    {
        Code = code;
        Name = RoutingPresets.RegionName(code);
        _isPicked = isPicked;
        _toggled = toggled;
    }

    /// <summary>
    /// Код региона, каким он стоит в правиле geoip.
    /// </summary>
    public string Code { get; }

    /// <summary>
    /// Имя региона.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Код региона у имени; у категории без имени пуст.
    /// </summary>
    public string Badge => string.Equals(Name, Code, StringComparison.OrdinalIgnoreCase)
        ? string.Empty
        : Code.ToUpperInvariant();

    /// <summary>
    /// Отмечен ли регион.
    /// </summary>
    [ObservableProperty]
    private bool _isPicked;

    partial void OnIsPickedChanged(bool value) => _toggled(this);
}
