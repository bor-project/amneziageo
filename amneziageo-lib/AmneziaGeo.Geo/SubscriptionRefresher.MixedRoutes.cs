using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static async Task<SubscriptionProfile> ReadMixedRoutesAsync(
        MixedRoutePart routes,
        SubscriptionProfile held,
        bool sameScope,
        Func<Uri, string, Task<byte[]>> download)
    {
        if (routes.Part is not { } part)
        {
            var removed = SubscriptionCodec.ReadMixedRouteContent(null);
            var payload = removed.Encode();
            return held with { RouteRevision = string.Empty, RoutePayload = payload };
        }

        if (routes.Data is { } data)
        {
            var text = data.GetRawText();
            var bytes = Encoding.UTF8.GetBytes(text);
            var revision = SubscriptionCodec.Digest(bytes);
            if (revision != part.Revision)
            {
                throw StaleSnapshot();
            }

            return KeepRoutes(held, part.Revision, bytes);
        }

        if (sameScope && held.RouteRevision == part.Revision && OfferedRoutes.Decode(held.RoutePayload) is { State: "ready" })
        {
            return held;
        }

        var content = await download(part.Url, part.Revision).ConfigureAwait(false);
        return KeepRoutes(held, part.Revision, content);
    }

    private static SubscriptionProfile KeepRoutes(SubscriptionProfile held, string revision, byte[] bytes)
    {
        var routes = SubscriptionCodec.ReadMixedRouteContent(bytes);
        var payload = routes.Encode();
        return held with { RouteRevision = revision, RoutePayload = payload };
    }

    private static bool MatchesBytes(string text, string revision)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return SubscriptionCodec.Digest(bytes) == revision;
    }
}
