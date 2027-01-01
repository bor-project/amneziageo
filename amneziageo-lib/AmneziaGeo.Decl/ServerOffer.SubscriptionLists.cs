using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed partial class ServerOffer
{
    private SubscriptionLists? _subscriptionLists;

    internal async Task<ServerOffer> WithSubscriptionListsAsync(
        IStateStore store,
        SubscriptionMember member,
        string? text,
        CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var source = subscriptions.FirstOrDefault(row => row.Name == member.Subscription);
        if (source is null)
        {
            return this;
        }

        try
        {
            var catalog = SubscriptionRoutingCatalog.Read(source);
            var lists = catalog?.For(member, text);
            if (lists is null)
            {
                return this;
            }

            var offer = (ServerOffer)MemberwiseClone();
            offer._subscriptionLists = lists;
            return offer;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return this;
        }
    }
}
