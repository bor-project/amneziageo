using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    internal const string NeedsOriginal = SubscriptionEntry.NeedsOriginal;

    internal Func<Uri, byte[], CancellationToken, Task<byte[]>>? ReadLinked { get; init; }

    private static bool Offline(Exception ex) => ex switch
    {
        TimeoutException or TaskCanceledException => true,
        HttpRequestException { StatusCode: { } status } => status is HttpStatusCode.RequestTimeout
            or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } error =>
            error.InnerException is SocketException or IOException { InnerException: null or SocketException },
        HttpRequestException error => error.InnerException is not AuthenticationException,
        _ => false,
    };

    internal Task<SubscriptionResult> RefreshStandaloneAsync(string config, bool preview, CancellationToken ct,
        string? revision = null, string? expectedBase = null) =>
        LockedAsync(async () =>
        {
            if (revision is not null)
            {
                var pending = await ConfigurationUpdates.ReadAsync(store, config, ct).ConfigureAwait(false);
                if (pending is null || pending.Revision != revision || expectedBase is not null && pending.BaseRevision != expectedBase)
                {
                    return Stale();
                }

                expectedBase = pending.BaseRevision;
            }

            return await PublicAsync(null, ct, config, preview, revision, expectedBase).ConfigureAwait(false)
                ?? (revision is null ? new(0, 0, 0, []) : Stale());
        }, ct);

    private async Task<SubscriptionResult?> PublicAsync(Subscription? subscription, CancellationToken ct,
        string? onlyConfig = null, bool preview = false, string? expectedRevision = null, string? expectedBase = null)
    {
        var rewritten = new List<string>();
        var reconnect = new List<string>();
        try
        {
            var result = await UpdatePublicAsync(subscription, rewritten, reconnect, onlyConfig, preview, expectedRevision, expectedBase, ct)
                .ConfigureAwait(false);
            if (subscription is not null && result is { Ok: false })
            {
                await CheckFailedAsync(subscription, result.Error, ct).ConfigureAwait(false);
            }

            return result;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested && rewritten.Count > 0)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return new(0, rewritten.Count, 0, rewritten) { Reconnect = reconnect };
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or WgConfigFormatException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return new(0, rewritten.Count, 0, rewritten, "configuration-update-write-failed") { Reconnect = reconnect };
        }
    }

    private async Task<SubscriptionResult?> UpdatePublicAsync(
        Subscription? subscription,
        List<string> rewritten,
        List<string> reconnect,
        string? onlyConfig,
        bool preview,
        string? expectedRevision,
        string? expectedBase,
        CancellationToken ct,
        Verification? verification = null)
    {
        ct.ThrowIfCancellationRequested();
        var members = subscription is null
            ? [new SubscriptionMember(string.Empty, string.Empty, onlyConfig!)]
            : await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);
        var sources = new List<PublicSource>();
        var replicas = new List<XrayMirrorChange>();
        var missingSource = false;
        var identities = new HashSet<long>();
        var configs = new HashSet<string>(StringComparer.Ordinal);
        var owner = default(LinkedNodes);
        foreach (var member in members.Where(one => one.Present))
        {
            var name = member.ConfigName;
            if (verification is not null && !verification.Changes.ContainsKey(name))
            {
                continue;
            }

            var selected = onlyConfig is null || onlyConfig == name;
            var generation = ServerOfferStore.CacheGeneration(store, name);
            var text = await library.TextAsync(name, ct).ConfigureAwait(false);
            if (subscription is not null && verification is null && text is not null && XrayLinkCodec.IsLink(text))
            {
                if (!selected)
                {
                    continue;
                }

                var replica = await XrayChangeAsync(subscription, member, generation, text, ct).ConfigureAwait(false);
                if (replica is null || !configs.Add(name))
                {
                    return NeedOriginal();
                }

                if (expectedRevision is not null && (ConfigurationRevision.Of(replica.After) != expectedRevision
                    || ConfigurationRevision.Of(text) != expectedBase))
                {
                    return Stale();
                }

                replicas.Add(replica);
                continue;
            }
            if (text is null || ConfigServices.Target(text) is not { } target)
            {
                if (selected && subscription is not null)
                {
                    return NeedOriginal();
                }

                continue;
            }

            var (kept, linkedTargetChanged) = await ServerOfferStore.ReadBindingAsync(store, name, target, ct).ConfigureAwait(false);
            if (selected && linkedTargetChanged)
            {
                return NeedOriginal();
            }

            if (kept?.Offer is not { } offer || !offer.Features.TryGetValue(LinkedNodes.Access, out var raw))
            {
                missingSource |= selected;
                continue;
            }

            if (offer.Subscription()?.Url != subscription?.Url
                || LinkedNodes.Read(offer, DateTimeOffset.UtcNow) is not { } nodes
                || subscription is null && !nodes.Nodes.Any(item => item.Role == "amnezia" && item.Id == "profile"))
            {
                if (selected)
                {
                    return NeedOriginal();
                }

                continue;
            }

            owner ??= nodes;
            if (!configs.Add(name) || !identities.Add(nodes.Member) || nodes.Issuer != owner.Issuer
                || nodes.SigningKey != owner.SigningKey || nodes.Subscription != owner.Subscription)
            {
                return NeedOriginal();
            }

            if (!selected)
            {
                continue;
            }

            if (offer.Subscription() is { Fault.Length: > 0 } rejected)
            {
                return new(0, 0, 0, [], rejected.Fault);
            }

            if (nodes.ServerKey != target.ServerKey || !Curve25519.IsKey(target.PrivateKey)
                || nodes.ClientKey != Curve25519.PublicOf(target.PrivateKey))
            {
                return NeedOriginal();
            }

            var mirrors = AuthorizedMirrors(nodes, raw, subscription is null);
            if (mirrors.Count == 0)
            {
                return NeedOriginal();
            }

            if (verification is not null)
            {
                var listener = verification.Changes[name].Listener;
                var origin = listener.Source!;
                if (origin.Generation != generation || origin.Before != text || origin.Member != member
                    || origin.Nodes.Revision != nodes.Revision || origin.Nodes.Issuer != nodes.Issuer
                    || origin.Nodes.SigningKey != nodes.SigningKey || !mirrors.Any(item => item.Entry == listener.Entry))
                {
                    return Stale();
                }
            }

            var key = RevisionKey(nodes);
            sources.Add(new PublicSource(member, text, generation, nodes, key, offer, mirrors));
        }

        var available = sources.Count;
        available += replicas.Count;
        if (available == 0)
        {
            return null;
        }

        if (missingSource || verification is not null && sources.Count != verification.Changes.Count)
        {
            return NeedOriginal();
        }

        var changes = new List<PublicChange>();
        var started = Stopwatch.GetTimestamp();
        foreach (var source in sources)
        {
            var held = await store.GetSettingAsync(source.Key, ct).ConfigureAwait(false);
            var budget = (_fetchTimeout - Stopwatch.GetElapsedTime(started)) / (sources.Count - changes.Count);
            var notice = verification?.Changes[source.Member.ConfigName];
            var (update, failure) = await ReadPublicAsync(source, held, subscription, budget, ct, notice).ConfigureAwait(false);
            if (update is null)
            {
                return failure is null ? null : new(0, 0, 0, [], failure);
            }

            if (expectedRevision is not null && (ConfigurationRevision.Of(update.Text) != expectedRevision
                || ConfigurationRevision.Of(source.Before) != expectedBase))
            {
                return Stale();
            }

            changes.Add(new PublicChange(source, update));
        }

        var leases = new List<IDisposable>();
        var proxyPolicies = new List<(string Name, string Text)>();
        try
        {
            foreach (var change in changes.OrderBy(item => item.Source.Member.ConfigName, StringComparer.Ordinal))
            {
                var source = change.Source;
                var name = source.Member.ConfigName;
                var lease = await ServerOfferStore.EnterCacheWriteAsync(store, name, source.Generation, ct).ConfigureAwait(false);
                if (lease is null)
                {
                    return Stale();
                }

                leases.Add(lease);
                var offered = await ServerOfferStore.ReadAsync(store, name, source.Before, ct).ConfigureAwait(false);
                if (await library.TextAsync(name, ct).ConfigureAwait(false) != source.Before
                    || !await StillBoundAsync(subscription, source.Member, ct).ConfigureAwait(false)
                    || LinkedNodes.Read(offered, DateTimeOffset.UtcNow) is not { } latest
                    || latest.Revision != source.Nodes.Revision || latest.Issuer != source.Nodes.Issuer
                    || !offered.Features.TryGetValue(LinkedNodes.Access, out var access)
                    || !AuthorizedMirrors(latest, access, subscription is null).Any(item => item.Entry == change.Update.Source))
                {
                    return Stale();
                }
            }

            foreach (var replica in replicas.OrderBy(item => item.Member.ConfigName, StringComparer.Ordinal))
            {
                var name = replica.Member.ConfigName;
                var lease = await ServerOfferStore.EnterCacheWriteAsync(store, name, replica.Generation, ct).ConfigureAwait(false);
                if (lease is null)
                {
                    return Stale();
                }

                leases.Add(lease);
                if (subscription is null || subscription.Expires <= DateTimeOffset.UtcNow
                    || await library.TextAsync(name, ct).ConfigureAwait(false) != replica.Before
                    || !await StillBoundAsync(subscription, replica.Member, ct).ConfigureAwait(false)
                    || !await XrayAuthorizedAsync(subscription, replica, ct).ConfigureAwait(false))
                {
                    return Stale();
                }
            }
            if (verification is not null && (!await verification.Enabled(ct).ConfigureAwait(false)
                || subscription?.Expires <= DateTimeOffset.UtcNow))
            {
                return Stale();
            }

            foreach (var (source, update) in changes)
            {
                var name = source.Member.ConfigName;
                if (preview)
                {
                    await ConfigurationUpdates.SaveAsync(store, name, source.Before, update.Text, ct).ConfigureAwait(false);
                }
                else
                {
                    if (!SubscriptionMerge.SameText(source.Before, update.Text))
                    {
                        await library.EditAsync(name, update.Text, ct).ConfigureAwait(false);
                        rewritten.Add(name);
                        await ServerOfferStore.RetainLinksUnderLeaseAsync(store, name, source.Offer, update.Text).ConfigureAwait(false);
                        if (SubscriptionMerge.OnlyProxyOrderOrDefaultChanged(source.Before, update.Text))
                        {
                            proxyPolicies.Add((name, update.Text));
                        }
                        else
                        {
                            reconnect.Add(name);
                        }
                    }

                    await ConfigurationUpdates.ClearAsync(store, name, CancellationToken.None).ConfigureAwait(false);
                }

                var stamp = string.Create(CultureInfo.InvariantCulture, $"{update.Revision}:{update.Digest}");
                await store.SetSettingAsync(source.Key, stamp, CancellationToken.None).ConfigureAwait(false);
            }

            foreach (var replica in replicas)
            {
                var name = replica.Member.ConfigName;
                if (preview)
                {
                    await ConfigurationUpdates.SaveAsync(store, name, replica.Before, replica.After, ct).ConfigureAwait(false);
                }
                else
                {
                    if (replica.Before != replica.After)
                    {
                        await library.EditAsync(name, replica.After, ct).ConfigureAwait(false);
                        rewritten.Add(name);
                        reconnect.Add(name);
                        await XrayOrigin.UpdateLinkAsync(store, name, replica.Before, replica.After, CancellationToken.None).ConfigureAwait(false);
                        await ServerOfferStore.RetainLinksUnderLeaseAsync(store, name, replica.Offer, replica.After).ConfigureAwait(false);
                    }

                    if (replica.Member.Profile is { } profile && replica.Variants.Length > 0 && profile.Variants != replica.Variants)
                    {
                        var revision = ConfigurationRevision.Of(replica.After);
                        var updated = profile with { Variants = replica.Variants, InitialHash = string.Empty, AppliedHash = revision };
                        var changed = replica.Member with { Profile = updated };
                        await store.SaveSubscriptionMemberAsync(changed, CancellationToken.None).ConfigureAwait(false);
                    }

                    await ConfigurationUpdates.ClearAsync(store, name, CancellationToken.None).ConfigureAwait(false);
                }

                if (replica.StampKey.Length != 0)
                {
                    await store.SetSettingAsync(replica.StampKey, replica.Stamp, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            foreach (var lease in leases)
            {
                lease.Dispose();
            }
        }

        await ApplyProxyCatalogsAsync(proxyPolicies, CancellationToken.None).ConfigureAwait(false);
        if (subscription is null || (verification is not null && rewritten.Count == 0))
        {
            return new(0, rewritten.Count, 0, rewritten) { Reconnect = reconnect };
        }

        var latestSubscription = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(one => one.Name == subscription.Name && one.Url == subscription.Url);
        if (latestSubscription is not null)
        {
            var now = DateTimeOffset.UtcNow;
            var saved = verification is null
                ? latestSubscription with { CheckedAt = now, LastError = "" }
                : latestSubscription with { LinkedAppliedAt = now };
            await store.SaveSubscriptionAsync(saved, ct)
                .ConfigureAwait(false);
        }

        return new(0, rewritten.Count, 0, rewritten) { Reconnect = reconnect };
    }

    private async Task<bool> StillBoundAsync(Subscription? subscription, SubscriptionMember member, CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(subscription?.Name, ct).ConfigureAwait(false);
        if (subscription is null)
        {
            return !members.Any(one => one.ConfigName == member.ConfigName);
        }

        return members.Contains(member) && (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).Any(one =>
            one.Name == subscription.Name && one.Url == subscription.Url && one.Pin == subscription.Pin && one.Fault.Length == 0);
    }

    private async Task<(MirrorUpdate? Update, string? Failure)> ReadPublicAsync(
        PublicSource source,
        string? held,
        Subscription? subscription,
        TimeSpan budget,
        CancellationToken ct,
        Notice? notice)
    {
        var nodes = source.Nodes;
        var saved = held?.Split(':', 2);
        var minimum = long.TryParse(saved?[0], NumberStyles.None, CultureInfo.InvariantCulture, out var previous) ? previous : 0;
        if (notice is not null)
        {
            if (notice.Revision <= minimum)
            {
                return (null, NeedsOriginal);
            }

            minimum = notice.Revision;
        }

        var entries = source.Mirrors;
        var started = Stopwatch.GetTimestamp();
        var unreachable = false;
        var tlsError = default(string);
        var newest = default(MirrorUpdate);
        var digests = new Dictionary<long, string>();
        if (saved is [_, var digest])
        {
            digests[previous] = digest;
        }

        if (notice is not null)
        {
            digests[notice.Revision] = notice.Digest;
        }

        for (var index = 0; index < entries.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var name = source.Member.ConfigName;
            var offer = await ServerOfferStore.ReadAsync(store, name, source.Before, ct).ConfigureAwait(false);
            if (ServerOfferStore.CacheGeneration(store, name) != source.Generation
                || LinkedNodes.Read(offer, DateTimeOffset.UtcNow) is not { } latest || latest.Revision != nodes.Revision
                || latest.Issuer != nodes.Issuer || offer.Subscription()?.Url != subscription?.Url
                || offer.Subscription() is { Fault.Length: > 0 } || !await StillBoundAsync(subscription, source.Member, ct).ConfigureAwait(false))
            {
                return (null, NeedsOriginal);
            }

            var remaining = budget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                unreachable = true;
                break;
            }

            var (entry, address) = entries[index];
            try
            {
                if (LinkedProfileReader.Target(latest, entry, DateTimeOffset.UtcNow) != address)
                {
                    continue;
                }

                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var share = remaining / (entries.Count - index);
                attempt.CancelAfter(share < TimeSpan.FromSeconds(5) ? share : TimeSpan.FromSeconds(5));
                var pass = JsonSerializer.SerializeToUtf8Bytes(entry.Pass, LinkedProfileReader.Json);
                var endpoint = notice is null ? address : new Uri(address.AbsoluteUri + "/current");
                var response = await (ReadLinked ?? http.ReadPublicProfileAsync)(endpoint, pass, attempt.Token).ConfigureAwait(false);
                attempt.Token.ThrowIfCancellationRequested();
                var now = DateTimeOffset.UtcNow;
                var transfer = notice is not null;
                if (LinkedProfileReader.Merge(nodes, entry, source.Before, response, now, minimum, transfer) is not { } update)
                {
                    continue;
                }

                if (digests.TryGetValue(update.Revision, out var known) && known != update.Digest)
                {
                    return (null, NeedsOriginal);
                }

                digests[update.Revision] = update.Digest;
                if (newest is null || update.Revision > newest.Revision)
                {
                    newest = new(entry, update.Revision, update.Digest, update.Text);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException
                || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                if (Offline(ex) || ex is IOException or OperationCanceledException)
                {
                    unreachable = true;
                }
                else
                {
                    tlsError ??= SubscriptionTls.Message(ex, address.AbsoluteUri);
                }
            }
            catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or WgConfigFormatException or InvalidDataException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        ct.ThrowIfCancellationRequested();
        var failure = tlsError ?? (unreachable ? null : NeedsOriginal);
        return (newest, newest is null ? failure : null);
    }

    private static List<(LinkedAccess Entry, Uri Address)> AuthorizedMirrors(LinkedNodes nodes, JsonElement raw, bool standalone)
    {
        var result = new List<(LinkedAccess, Uri)>();
        try
        {
            if (raw.Deserialize<LinkedAccessList>(LinkedProfileReader.Json) is not { Entries.Length: <= 128 } access
                || access.Revision != nodes.Revision)
            {
                return result;
            }

            var seen = new HashSet<(Guid, string)>();
            foreach (var entry in access.Entries)
            {
                try
                {
                    if (entry is not null && entry.Role == (standalone ? "amnezia" : "subscriptions")
                        && LinkedProfileReader.Target(nodes, entry, DateTimeOffset.UtcNow) is { } address
                        && seen.Add((entry.Server, entry.Role)))
                    {
                        result.Add((entry, address));
                    }
                }
                catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        return result;
    }

    private sealed record MirrorUpdate(LinkedAccess Source, long Revision, string Digest, string Text);

    private sealed record PublicSource(SubscriptionMember Member, string Before, long Generation,
        LinkedNodes Nodes, string Key, ServerOffer Offer, IReadOnlyList<(LinkedAccess Entry, Uri Address)> Mirrors);

    private sealed record PublicChange(PublicSource Source, MirrorUpdate Update);

    private static SubscriptionResult NeedOriginal() => new(0, 0, 0, [], NeedsOriginal);
    private static SubscriptionResult Stale() => new(0, 0, 0, [], "configuration-update-stale");
}
