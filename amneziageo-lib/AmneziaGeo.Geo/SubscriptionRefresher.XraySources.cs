using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private sealed record XrayMirrorChange(
        SubscriptionMember Member,
        long Generation,
        string Before,
        string After,
        string StampKey,
        string Stamp)
    {
        public string Variants { get; init; } = string.Empty;
        public ServerOffer Offer { get; init; } = ServerOffer.None;
        public XrayVerifiedSource? Source { get; init; }
        public XrayVerifiedReplica? Replica { get; init; }

        public override string ToString() => Member.ConfigName;
    }

    private sealed record XrayBinding(
        XraySignedTicket Ticket,
        ServerOffer Offer,
        IReadOnlyList<XrayVerifiedSource> Sources)
    {
        public override string ToString() => "Xray binding";
    }

    private async Task<XrayBinding?> ReadXrayBindingAsync(
        Subscription subscription,
        SubscriptionMember member,
        string before,
        CancellationToken ct)
    {
        var name = member.ConfigName;
        var ticket = await XrayOrigin.ReadAsync(store, name, ct, before).ConfigureAwait(false);
        if (ticket is null || member.Issuer != ticket.Issuer.ToString("D")
            || member.SourceId != ticket.Subscription || member.MemberId != ticket.Member)
        {
            return null;
        }

        var offer = await ServerOfferStore.ReadAsync(store, name, before, ct).ConfigureAwait(false);
        if (offer.Subscription() is not { Fault.Length: 0 } source
            || !SubscriptionCodec.SameFeed(subscription.Url, source.Url)
            || subscription.FromHello && subscription.Pin != source.Pin)
        {
            return null;
        }

        var sources = XrayMirrorVerifier.Sources(ticket, offer, DateTimeOffset.UtcNow);
        return sources.Count == 0 ? null : new XrayBinding(ticket, offer, sources);
    }

    private async Task<XrayMirrorChange?> XrayChangeAsync(
        Subscription subscription,
        SubscriptionMember member,
        long generation,
        string before,
        CancellationToken ct)
    {
#if DEBUG
        if (ReadXrayOffer is not null || ConfigServices.HelloTarget(before) is XrayHelloTarget && member.Issuer.Length == 0)
        {
            return await MockXrayChangeAsync(subscription, member, generation, before, ct).ConfigureAwait(false);
        }
#endif
        var binding = await ReadXrayBindingAsync(subscription, member, before, ct).ConfigureAwait(false);
        if (binding is null)
        {
            return null;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_fetchTimeout);
        var share = _fetchTimeout / binding.Sources.Count;
        foreach (var source in binding.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (limit.IsCancellationRequested || source.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                continue;
            }

            var nonce = SignedHelloHttp.Nonce();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            attempt.CancelAfter(share);
            try
            {
                var response = await SignedHelloHttp.PostAsync(
                    source.Address, source.Pass, nonce, null, attempt.Token).ConfigureAwait(false);
                if (response.Status != 200 || attempt.IsCancellationRequested)
                {
                    continue;
                }

                var replica = XrayMirrorVerifier.ReadReplica(
                    binding.Ticket, source, response.Body, nonce, DateTimeOffset.UtcNow);
                if (replica is null
                    || XrayReplicaSelection.Select(before, member.Variants, replica) is not { } choice
                    || !await XrayOrigin.AcceptRevisionAsync(
                        store, source.Scope, replica.Revision, ct, replica.Digest, dryRun: true).ConfigureAwait(false))
                {
                    continue;
                }

                return new XrayMirrorChange(member, generation, before, choice.Selected, "", "")
                {
                    Offer = binding.Offer,
                    Source = source,
                    Replica = replica,
                    Variants = choice.Variants,
                };
            }
            catch (OperationCanceledException ex) when (attempt.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                var kind = ex.GetType().Name;
                System.Diagnostics.Debug.WriteLine(kind, "Xray mirror timeout");
            }
        }

        ct.ThrowIfCancellationRequested();
        return null;
    }

    private async Task<bool> XrayAuthorizedAsync(
        Subscription subscription,
        XrayMirrorChange change,
        CancellationToken ct)
    {
#if DEBUG
        if (change.Source is null)
        {
            var current = await MockXrayChangeAsync(
                subscription, change.Member, change.Generation, change.Before, ct).ConfigureAwait(false);
            return current == change;
        }
#endif
        var binding = await ReadXrayBindingAsync(subscription, change.Member, change.Before, ct).ConfigureAwait(false);
        if (binding is null || change.Replica is not { } replica || change.Source is not { } source
            || replica.ExpiresAt <= DateTimeOffset.UtcNow
            || !binding.Sources.Any(item => item.Scope == source.Scope && JsonElement.DeepEquals(item.Raw, source.Raw)))
        {
            return false;
        }

        return await XrayOrigin.AcceptRevisionAsync(
            store, source.Scope, replica.Revision, ct, replica.Digest).ConfigureAwait(false);
    }
}
