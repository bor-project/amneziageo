using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class RetryProbeTargets
{
    public static async Task<IReadOnlyList<DialProbeTarget>> ForConfigAsync(IStateStore store, string config, CancellationToken ct)
    {
        var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var catalog = TransportProxyCatalog.For(store);
        var candidates = await catalog.FailoverAsync(config, ct).ConfigureAwait(false);
        if (candidates is null)
        {
            var proxy = await catalog.ResolveAsync(config, ct).ConfigureAwait(false);
            return [DialProbeTarget.FromConfig(text, proxy)];
        }

        var targets = new List<DialProbeTarget>();
        foreach (var reference in candidates)
        {
            try
            {
                var proxy = await catalog.ResolveCandidateAsync(config, reference, ct).ConfigureAwait(false);
                targets.Add(DialProbeTarget.FromConfig(text, proxy));
            }
            catch (TransportProxyFault ex)
            {
                System.Diagnostics.Trace.WriteLine(ex);
            }
        }

        return targets;
    }
}
