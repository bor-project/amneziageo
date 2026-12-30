using AmneziaGeo.Localization;

namespace AmneziaGeo.Ui.ViewModels;

/// <summary>
/// A server option backed by its live configuration row.
/// </summary>
internal sealed record ConfigChoice
{
    /// <summary>
    /// ctor
    /// </summary>
    public ConfigChoice(ConfigItemViewModel? config)
    {
        Config = config;
    }

    public static ConfigChoice None { get; } = new(config: null);

    public ConfigItemViewModel? Config { get; }

    public string Name => Config?.Name ?? Loc.Instance.Get("ConfigChoice_NoneLabel");

    public bool IsNone => Config is null;

    public bool IsReal => Config is not null;
}
