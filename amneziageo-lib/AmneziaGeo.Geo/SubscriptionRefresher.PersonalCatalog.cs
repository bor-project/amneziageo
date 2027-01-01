using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private async Task<bool> StageCatalogAsync(
        PersonalRun run,
        PersonalManifest manifest,
        CancellationToken ct)
    {
        var saved = run.Current.Personal!.RoutingCatalog;
        run.StagedCatalog = null;
        if (manifest.RoutingCatalog is not { } stamp)
        {
            run.StagedCatalog = manifest.State is "blocked" or "revoked" ? null : saved;
            return true;
        }

        try
        {
            if (run.Request.Selective || run.Request.Preview)
            {
                run.StagedCatalog = saved is not null && saved.Stamp == stamp && saved.Valid() ? saved : null;
                return true;
            }

            run.StagedCatalog = await ReadCatalogAsync(run, manifest, stamp, saved, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (PersonalFailure(ex))
        {
            http.ReportPersonalFailure(ex);
            ct.ThrowIfCancellationRequested();
            run.Error = PersonalError(ex);
            return false;
        }
    }

    private static async Task<PersonalRoutingCatalog> ReadCatalogAsync(
        PersonalRun run,
        PersonalManifest manifest,
        PersonalCatalogStamp stamp,
        PersonalRoutingCatalog? saved,
        CancellationToken ct)
    {
        if (saved?.Stamp is { } previous && (previous.Updated > stamp.Updated
            || previous.Updated == stamp.Updated && previous != stamp))
        {
            throw StaleSnapshot();
        }

        if (stamp.State == "removed")
        {
            return new PersonalRoutingCatalog(stamp, string.Empty);
        }

        if (saved is not null && saved.Stamp?.Revision == stamp.Revision && saved.Valid())
        {
            return saved with { Stamp = stamp };
        }

        var profile = manifest.Items.First(item => item.State == "ready");
        var bytes = await run.Client.CatalogAsync(profile, stamp, ct).ConfigureAwait(false);
        run.Remaining -= bytes.Length;
        if (run.Remaining < 0 || !PersonalRoutingCatalog.ValidContent(bytes))
        {
            throw InvalidSnapshot();
        }

        var payload = StrictUtf8.GetString(bytes);
        return new PersonalRoutingCatalog(stamp, payload);
    }
}
