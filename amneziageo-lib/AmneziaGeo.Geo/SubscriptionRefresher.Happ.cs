using System.Diagnostics;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static SubscriptionSnapshot ReadExternal(Source source, Feed feed)
    {
        var text = Encoding.UTF8.GetString(feed.Bytes);
        var subscribe = !feed.Marked && !source.Subscription.FromHello;
        var happ = subscribe ? HappRoutingCodec.Read(source.Address, text, feed.HappRouting) : null;
        var content = happ?.Body ?? text;
        if (LinkedProfileReader.IsPublic(content))
        {
            throw new InvalidOperationException(NeedsOriginal);
        }

        var configs = SubscriptionCodec.Parse(content).Select(WorkingProfile).ToArray();
        var snapshot = new SubscriptionSnapshot(configs, feed.Title, feed.Hours, feed.Usage, feed.Revision, feed.Marked);
        if (happ is null || !configs.Any(item => XrayClientProfile.IsConfig(item.ConfText)))
        {
            return snapshot;
        }

        if (happ.Incomplete)
        {
            Trace.TraceWarning("Ignored an invalid Happ routing profile in a subscription.");
        }

        var catalog = HappRoutingCodec.Merge(happ, source.Subscription.RoutingCatalogPayload, DateTimeOffset.UtcNow);
        return catalog is null ? snapshot : snapshot with
        {
            RoutingCatalogRevision = catalog.Revision,
            RoutingCatalogPayload = catalog.Payload,
        };
    }
}
