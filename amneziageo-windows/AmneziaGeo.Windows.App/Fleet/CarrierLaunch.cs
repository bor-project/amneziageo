using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App.Fleet;

internal static class CarrierLaunch
{
    private const string Staged = ",staged";

    internal static string Format(
        TunnelDuties duties,
        bool staging)
    {
        var value = duties.Format();
        return staging && duties == TunnelDuties.Sole ? value + Staged : value;
    }

    internal static bool Staging(string? value)
    {
        return value?.EndsWith(Staged, StringComparison.Ordinal) == true;
    }

    internal static bool Ready(
        RuntimeSnapshotPipe.VpnPeer? peer,
        uint expected,
        uint? current,
        bool requireResolver)
    {
        return expected != 0 && current == expected && peer is { Guarded: true, RoutesReady: true }
            && (!requireResolver || peer.ResolverReady);
    }

    internal static IReadOnlyList<string> Prepare(
        IReadOnlyList<string> planned,
        bool staging,
        out IReadOnlyList<string> deferred)
    {
        if (!staging)
        {
            deferred = [];
            return planned;
        }

        var initial = TunnelRunner.AssignedRanges(planned, false);
        deferred = [.. planned.Except(initial, StringComparer.Ordinal)];
        return initial;
    }
}
