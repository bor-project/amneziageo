using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal static class SignedXrayHello
{
    internal static async Task<HelloReply> AskAsync(
        IStateStore store,
        SignedXrayTarget target,
        TimeProvider time,
        CancellationToken ct,
        string revision = "v1",
        string? connectionDevice = null,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect = null,
        SubscriptionSyncRequest? subscription = null,
        PersonalHelloAccess? access = null)
    {
        var ticket = target.Ticket;
        var connecting = connectionDevice is not null;
        var hwid = connectionDevice ?? await XrayOrigin.HwidAsync(store, ct).ConfigureAwait(false);
        var nonce = SignedHelloHttp.Nonce();
        var (status, body) = await SignedHelloHttp.PostAsync(
            ticket.Address, ticket.Envelope, nonce, hwid, ct, revision, connecting, connect, subscription, access)
            .ConfigureAwait(false);
        if (status != 200)
        {
            var fault = status == 404 ? "hello-absent" : "hello-unavailable";
            return new HelloReply(null, false, fault);
        }

        var now = time.GetUtcNow();
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, nonce, now, 0);
        if (answer is null)
        {
            return new HelloReply(null, false, "hello-bad-answer");
        }

        var offer = answer.Offer is null ? null : CommonFeatures(answer.Offer);
        return new HelloReply(offer, true) { SignedAnswer = answer };
    }

    private static ServerOffer CommonFeatures(ServerOffer offer)
    {
        var allowed = offer.Features.Where(pair => pair.Key is "admission" or "xrayProfile" or "xraySources" or OfferedRoutes.Feature or ProfilePolicy.Feature
            or ServerOffer.SubscriptionFeature or ServerOffer.DnsFeature or ServerOffer.SourcesFeature
            or ServerOffer.PresetsFeature or ServerOffer.UpdatesFeature or SubscriptionSyncOffer.Feature)
            .ToDictionary(StringComparer.Ordinal);
        return new ServerOffer(offer.Version, offer.Client, allowed);
    }

    internal static async Task<bool> IsCurrentAsync(
        IStateStore store,
        string config,
        string? text,
        SignedXrayTarget target,
        XrayVerifiedAnswer answer,
        CancellationToken ct)
    {
        var current = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? text;
        var point = await XrayOrigin.TargetAsync(store, config, current, ct).ConfigureAwait(false);
        if (point is not SignedXrayTarget || point.Mark() != target.Mark())
        {
            return false;
        }

        var ticket = target.Ticket;
        var scope = $"hello:{ticket.Issuer:N}:{ticket.Node:N}:{ticket.Profile:N}";
        return await XrayOrigin.AcceptRevisionAsync(store, scope, answer.Revision, ct, answer.Digest).ConfigureAwait(false);
    }
}
