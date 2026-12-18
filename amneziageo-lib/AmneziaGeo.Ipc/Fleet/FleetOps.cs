namespace AmneziaGeo.Ipc.Fleet;

/// <summary>
/// Requests only the mode answers. An agent with the flag off knows none of them and answers as it does any
/// other request it has no handler for.
/// </summary>
public static class FleetOps
{
    /// <summary>
    /// Command to ask for one server. Args: name, optionally "takeover" to take the machine's tunnels from
    /// another user.
    /// </summary>
    public const string Connect = "fleet-connect";

    /// <summary>
    /// Command to take one server out of the set; the rest stand. Args: name.
    /// </summary>
    public const string Disconnect = "fleet-disconnect";

    /// <summary>
    /// Command to name the server that carries what no rule sends elsewhere. Args: name.
    /// </summary>
    public const string SetPrimary = "fleet-set-primary";

    /// <summary>
    /// Command to give a server its role. Args: name, role (primary / reserve / neutral).
    /// </summary>
    public const string SetRole = "fleet-set-role";

    /// <summary>
    /// Command to put a server at a place in the chain. Args: name, place (the first carries the machine, a
    /// further one is the reserve in order, and nought is out of the chain).
    /// </summary>
    public const string SetSlot = "fleet-set-slot";

    /// <summary>
    /// Command to list the servers in the order the mode keeps them, which is the order it falls back through.
    /// Args: the names, in that order.
    /// </summary>
    public const string Reorder = "fleet-reorder";

    /// <summary>
    /// Command to say where one rule of a routing list rides. Args: list id, rule token, where it rides,
    /// where it goes while that one is down.
    /// </summary>
    public const string SetTarget = "fleet-set-target";

    public const string SaveRules = "fleet-save-rules";
}
