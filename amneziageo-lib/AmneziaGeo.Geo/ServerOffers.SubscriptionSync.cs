using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class ServerOffers
{
    public event Action<string>? SubscriptionUpdateNeeded;
    private static readonly TimeSpan SubscriptionNoticeInterval = TimeSpan.FromSeconds(30);
    private readonly Dictionary<string, string?> _subscriptionUpdates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Revision, DateTimeOffset Until)> _subscriptionNotices = new(StringComparer.Ordinal);

    private sealed record SubscriptionProbe(
        string Name,
        Uri Address,
        SubscriptionSyncRequest Request,
        bool HasRoutes,
        bool HasPresets,
        PersonalHelloAccess? Access = null,
        string? Device = null)
    {
        internal bool Accepts(SubscriptionSyncOffer? offer)
        {
            if (offer is null || offer.Format != Request.Format)
            {
                return false;
            }

            return Request.Format == SubscriptionSyncRequest.Personal
                ? offer.Url is null
                : Uri.TryCreate(offer.Url, UriKind.Absolute, out var address)
                    && address.Scheme == Uri.UriSchemeHttps && address.IdnHost == Address.IdnHost
                    && address.Port == Address.Port && address.AbsolutePath == Address.AbsolutePath
                    && address.UserInfo.Length == 0 && address.Fragment.Length == 0
                    && address.Query == "?format=mixed&routing=v1";
        }

        public override string ToString() => Name;
    }

    private async Task<SubscriptionProbe?> SubscriptionProbeAsync(
        string config,
        string? text,
        IHelloTarget target,
        CancellationToken ct)
    {
        if (target is not (ServiceTarget or SignedXrayTarget) || string.IsNullOrEmpty(text))
        {
            return null;
        }

        var members = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var member = members.FirstOrDefault(row => row.Present && row.ConfigName == config && row.Profile is not null);
        if (member?.Profile is not { } profile)
        {
            return null;
        }

        var revision = ConfigurationRevision.Of(text);
        if (profile.AppliedHash != revision && profile.InitialHash != revision && !profile.MatchesVariant(text))
        {
            return null;
        }

        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var subscription = subscriptions.FirstOrDefault(row => row.Name == member.Subscription);
        if (subscription is null)
        {
            return null;
        }

        var hasPresets = subscription.RoutingCatalogRevision.Length > 0 || subscription.Personal?.RoutingCatalog is not null;
        if (subscription.Personal is { State: "allowed" } personal && profile.Personal is { } installed)
        {
            var hasRoutes = installed.RoutePayload.Length > 0;
            return await PersonalProbeAsync(subscription, personal, target, hasRoutes, hasPresets, ct)
                .ConfigureAwait(false);
        }

        if (subscription.Personal is not null || !SubscriptionCodec.IsMixed(subscription.Url)
            || !Uri.TryCreate(subscription.Url, UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length > 0 || address.Fragment.Length > 0)
        {
            return null;
        }

        var applied = subscription.RoutingCatalogRevision.Length > 0 && subscription.Revision == subscription.Offered
            && SubscriptionCodec.IsRevision(subscription.Revision, 32) ? subscription.Revision : null;
        var probe = new SubscriptionSyncRequest(SubscriptionSyncRequest.Mixed, applied, Routing: "v1");
        var device = default(string);
        if (target is ServiceTarget service && service.Host.Equals(address.IdnHost, StringComparison.OrdinalIgnoreCase)
            && members.Any(row => row.Present && row.Subscription == subscription.Name
                && row.Issuer.Length > 0 && row.SourceId.Length > 0))
        {
            try
            {
                device = await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                _note?.Invoke("installation identity unavailable", ex);
                return null;
            }
        }

        return new SubscriptionProbe(subscription.Name, address, probe, profile.RoutePayload.Length > 0,
            hasPresets && profile.PresetIds.Length > 0, Device: device);
    }

    private async Task<SubscriptionProbe?> PersonalProbeAsync(
        Subscription subscription,
        PersonalSubscriptionState personal,
        IHelloTarget target,
        bool hasRoutes,
        bool hasPresets,
        CancellationToken ct)
    {
        try
        {
            var invitation = PersonalInvitation.Parse(personal.Invitation);
            var applied = !personal.Retry && personal.AppliedVersion == personal.Version
                && SubscriptionCodec.IsRevision(subscription.Revision, 32) ? subscription.Revision : null;
            var probe = new SubscriptionSyncRequest(
                SubscriptionSyncRequest.Personal, applied, invitation.Subscription, Protocol: invitation.Protocol);
            var access = await PersonalAccessAsync(invitation, target, ct).ConfigureAwait(false);
            return new SubscriptionProbe(subscription.Name, invitation.Endpoint, probe, hasRoutes, hasPresets, access);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            _note?.Invoke("personal subscription hello is unavailable", ex);
            return null;
        }
    }

    private async Task<PersonalHelloAccess?> PersonalAccessAsync(
        PersonalInvitation invitation,
        IHelloTarget target,
        CancellationToken ct)
    {
        var address = target switch
        {
            ServiceTarget { TlsPin.Length: 0 } service => ServerHello.Origin(service),
            SignedXrayTarget signed when signed.Ticket.Issuer == invitation.Issuer
                && signed.Ticket.SigningKey == invitation.SigningKey => signed.Ticket.Address,
            _ => string.Empty
        };
        if (!Uri.TryCreate(address, UriKind.Absolute, out var origin)
            || origin.Scheme != Uri.UriSchemeHttps || origin.IdnHost != invitation.Endpoint.IdnHost
            || origin.Port != invitation.Endpoint.Port)
        {
            return null;
        }

        try
        {
            var installation = await PersonalFeedClient.InstallationAsync(_store, invitation, false, ct).ConfigureAwait(false);
            var hardware = await XrayOrigin.HwidAsync(_store, ct).ConfigureAwait(false);
            return new PersonalHelloAccess(invitation.Endpoint, invitation.Token, installation, hardware);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
        {
            _note?.Invoke("personal subscription hello credentials are unavailable", ex);
            return null;
        }
    }

    private void SignalSubscriptionUpdate(SubscriptionProbe? probe, SubscriptionSyncOffer? stamp)
    {
        if (probe is null || stamp is not { State: "changed" or "check" })
        {
            return;
        }

        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_subscriptionNotices.TryGetValue(probe.Name, out var previous)
                && previous.Revision == stamp.Revision && previous.Until > now)
            {
                return;
            }

            var expired = _subscriptionNotices.Where(item => item.Value.Until <= now).Select(item => item.Key).ToArray();
            foreach (var name in expired)
            {
                _subscriptionNotices.Remove(name);
            }

            _subscriptionUpdates[probe.Name] = stamp.Revision;
            _subscriptionNotices[probe.Name] = (stamp.Revision, now + SubscriptionNoticeInterval);
        }

        SubscriptionUpdateNeeded?.Invoke(probe.Name);
    }

    internal Dictionary<string, string?> TakeSubscriptionUpdates()
    {
        lock (_lock)
        {
            var updates = new Dictionary<string, string?>(_subscriptionUpdates, StringComparer.Ordinal);
            _subscriptionUpdates.Clear();
            return updates;
        }
    }
}
