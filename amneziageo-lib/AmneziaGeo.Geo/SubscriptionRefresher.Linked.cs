using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    internal const string NeedsOriginal = "configuration-needs-original";

    internal Func<Uri, byte[], CancellationToken, Task<byte[]>>? ReadLinked { get; init; }

    private static bool Offline(Exception ex) => ex is TimeoutException or TaskCanceledException
        || ex is HttpRequestException error && (error.StatusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            || error.StatusCode is null && error.HttpRequestError != HttpRequestError.SecureConnectionError
            && error.InnerException is not System.Security.Authentication.AuthenticationException);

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
        try
        {
            return await UpdatePublicAsync(subscription, rewritten, onlyConfig, preview, expectedRevision, expectedBase, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested && rewritten.Count > 0)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return new(0, rewritten.Count, 0, rewritten);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or WgConfigFormatException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return new(0, rewritten.Count, 0, rewritten, "configuration-update-write-failed");
        }
    }

    private async Task<SubscriptionResult?> UpdatePublicAsync(Subscription? subscription, List<string> rewritten,
        string? onlyConfig, bool preview, string? expectedRevision, string? expectedBase, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var members = subscription is null
            ? [new SubscriptionMember(string.Empty, string.Empty, onlyConfig!)]
            : await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);
        var changes = new List<PublicChange>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_fetchTimeout);
        foreach (var member in members.Where(one => one.Present && (onlyConfig is null || one.ConfigName == onlyConfig)))
        {
            var name = member.ConfigName;
            var generation = ServerOfferStore.CacheGeneration(store, name);
            var text = await library.TextAsync(name, ct).ConfigureAwait(false);
            if (text is null || ConfigServices.Target(text) is not { } target)
            {
                if (subscription is not null)
                {
                    return NeedOriginal();
                }

                continue;
            }

            var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            if (offer.Subscription()?.Url != subscription?.Url || !offer.Features.TryGetValue(LinkedNodes.Access, out var raw)
                || LinkedNodes.Read(offer, now) is not { } nodes
                || subscription is null && !nodes.Nodes.Any(item => item.Role == "amnezia" && item.Id == "profile"))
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

            var key = string.Create(CultureInfo.InvariantCulture,
                $"profile-revision:{nodes.Issuer:D}:{nodes.Subscription}:{nodes.Member}:{nodes.Vpn}:{nodes.ClientKey}");
            var held = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            var minimum = long.TryParse(held, NumberStyles.None, CultureInfo.InvariantCulture, out var previous) ? previous : 0;
            var (update, unreachable) = await ReadPublicAsync(nodes, raw, text, minimum, subscription is null, limit.Token, ct).ConfigureAwait(false);
            if (unreachable)
            {
                return null;
            }

            if (update is null)
            {
                return NeedOriginal();
            }

            if (expectedRevision is not null && (ConfigurationRevision.Of(update.Value.Text) != expectedRevision
                || ConfigurationRevision.Of(text) != expectedBase))
            {
                return Stale();
            }

            changes.Add(new PublicChange(member, text, update.Value.Text, generation, nodes, key, update.Value.Revision, offer));
        }

        if (changes.Count == 0)
        {
            return null;
        }

        foreach (var change in changes)
        {
            var name = change.Member.ConfigName;
            using var lease = await ServerOfferStore.EnterCacheWriteAsync(store, name, change.Generation, ct).ConfigureAwait(false);
            if (lease is null || await library.TextAsync(name, ct).ConfigureAwait(false) != change.Before
                || !await StillBoundAsync(subscription, change.Member, ct).ConfigureAwait(false)
                || LinkedNodes.Read(await ServerOfferStore.ReadAsync(store, name, change.Before, ct).ConfigureAwait(false),
                    DateTimeOffset.UtcNow) is not { } latest || latest.Revision != change.Nodes.Revision
                || latest.Issuer != change.Nodes.Issuer || latest.Nodes.Length == 0)
            {
                return new(0, rewritten.Count, 0, rewritten, "configuration-update-stale");
            }

            if (preview)
            {
                await ConfigurationUpdates.SaveAsync(store, name, change.Before, change.After, ct).ConfigureAwait(false);
            }
            else
            {
                if (!SubscriptionMerge.SameText(change.Before, change.After))
                {
                    await library.EditAsync(name, change.After, ct).ConfigureAwait(false);
                    rewritten.Add(name);
                    await ServerOfferStore.RetainLinksUnderLeaseAsync(store, name, change.Offer, change.After).ConfigureAwait(false);
                }

                await ConfigurationUpdates.ClearAsync(store, name, CancellationToken.None).ConfigureAwait(false);
            }

            await store.SetSettingAsync(change.Key, change.Revision.ToString(CultureInfo.InvariantCulture), CancellationToken.None)
                .ConfigureAwait(false);
        }

        if (subscription is null)
        {
            return new(0, rewritten.Count, 0, rewritten);
        }

        var latestSubscription = (await store.ListSubscriptionsAsync(ct).ConfigureAwait(false))
            .FirstOrDefault(one => one.Name == subscription.Name && one.Url == subscription.Url);
        if (latestSubscription is not null)
        {
            await store.SaveSubscriptionAsync(latestSubscription with { CheckedAt = DateTimeOffset.UtcNow, LastError = "" }, ct)
                .ConfigureAwait(false);
        }

        return new(0, rewritten.Count, 0, rewritten);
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

    private async Task<((long Revision, string Text)? Update, bool Unreachable)> ReadPublicAsync(LinkedNodes nodes, JsonElement raw, string text,
        long minimum, bool standalone, CancellationToken limit, CancellationToken ct)
    {
        var unreachable = false;
        try
        {
            if (raw.Deserialize<LinkedAccessList>(LinkedProfileReader.Json) is not { Entries.Length: <= 128 } access
                || access.Revision != nodes.Revision)
            {
                return (null, false);
            }

            foreach (var entry in access.Entries.DistinctBy(item => (item?.Server, item?.Role)))
            {
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry is null || standalone && entry.Role != "amnezia"
                        || LinkedProfileReader.Target(nodes, entry, DateTimeOffset.UtcNow) is not { } address)
                    {
                        continue;
                    }

                    var pass = JsonSerializer.SerializeToUtf8Bytes(entry.Pass, LinkedProfileReader.Json);
                    var response = await (ReadLinked ?? http.ReadPublicProfileAsync)(address, pass, limit).ConfigureAwait(false);
                    if (LinkedProfileReader.Merge(nodes, entry, text, response, DateTimeOffset.UtcNow, minimum) is { } update)
                    {
                        return (update, false);
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException
                    || ex is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                    unreachable |= Offline(ex) || ex is IOException or OperationCanceledException;
                }
                catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or WgConfigFormatException)
                {
                    System.Diagnostics.Debug.WriteLine(ex);
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException or WgConfigFormatException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }

        return (null, unreachable);
    }

    private sealed record PublicChange(SubscriptionMember Member, string Before, string After, long Generation,
        LinkedNodes Nodes, string Key, long Revision, ServerOffer Offer);

    private static SubscriptionResult NeedOriginal() => new(0, 0, 0, [], NeedsOriginal);
    private static SubscriptionResult Stale() => new(0, 0, 0, [], "configuration-update-stale");
}
