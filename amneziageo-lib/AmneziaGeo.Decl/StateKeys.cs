namespace AmneziaGeo.Decl;

/// <summary>
/// Setting keys the agent and the store share.
/// </summary>
public static class StateKeys
{
    /// <summary>
    /// Name of the config the agent binds to.
    /// </summary>
    public const string SelectedTarget = "selected-target";

    /// <summary>
    /// Id of the globally selected routing list; empty turns routing off and leaves the config's own AllowedIPs.
    /// </summary>
    public const string SelectedRoutingList = "selected-routing-list";

    /// <summary>
    /// Initial routing selection for configurations without an explicit choice.
    /// </summary>
    public const string ConfigRoutingDefault = "config-routing-default";

    /// <summary>
    /// Prefix of configuration routing selections.
    /// </summary>
    public const string ConfigRoutingPrefix = "config-routing-list:";

    /// <summary>
    /// The addresses the geo sources took from servers, a source name and an address per line.
    /// </summary>
    public const string OfferedSourceAddresses = "geo-offered-urls";

    /// <summary>
    /// The project geo sources offered by the server.
    /// </summary>
    public const string ProjectGeoCatalog = "geo.project-catalog";
}
