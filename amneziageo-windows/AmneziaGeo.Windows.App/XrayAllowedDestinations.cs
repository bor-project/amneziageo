namespace AmneziaGeo.Windows.App;

internal sealed class XrayAllowedDestinations : ITunnelAllowedIps
{
    public static XrayAllowedDestinations Instance { get; } = new();
    public const string Tunnel = "tun";

    public void FlushWithdrawals()
    {
    }

    public bool AddAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs) => true;

    public bool RemoveAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs) => true;

    public void QueueRemoveAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs)
    {
    }
}
