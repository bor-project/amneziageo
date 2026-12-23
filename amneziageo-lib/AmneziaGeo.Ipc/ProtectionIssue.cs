namespace AmneziaGeo.Ipc;

/// <summary>
/// Describes a component failure reported by the Windows tunnel.
/// </summary>
public enum ProtectionIssue
{
    None,
    LaunchDenied,
    NetworkDenied,
    GatewayDenied,
    GatewayOverload,
    InterferenceSuspected,
    GatewayLoop
}
