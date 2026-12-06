namespace AmneziaGeo.Windows.App;

internal sealed record DnsListenerStatus(
    string? Ipv4,
    string? Ipv6,
    bool PortInUse,
    string? ConflictProcess,
    bool Encrypted = false);

internal sealed record DnsFailure(string Reason, string? Process = null)
{
    internal static DnsFailure From(DnsListenerStatus? listener, bool localServed)
    {
        if (listener?.PortInUse == true)
        {
            return new("port-in-use", listener.ConflictProcess);
        }

        return listener is { Encrypted: false } && !localServed
            ? new("proxy-no-response")
            : new("system-resolver");
    }
}
