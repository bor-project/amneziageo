using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private const int MaxListeners = 32;
    private static readonly ConditionalWeakTable<IStateStore, WatchState> Watchers = new();

    private sealed class WatchState
    {
        public int Listening;
        public int Next;
        public readonly Dictionary<string, DateTimeOffset> Retry = new(StringComparer.Ordinal);
        public readonly HashSet<string> Offline = new(StringComparer.Ordinal);
    }

    private sealed record Listener(
        Subscription Subscription,
        string Known,
        PublicSource? Source = null,
        LinkedAccess? Entry = null,
        FullBaseline? Baseline = null);

    private sealed record FullBaseline(
        IReadOnlyList<SubscriptionMember> Members,
        Dictionary<string, (long Generation, string? Text)> Configs);

    private sealed record Notice(Listener Listener, string Digest, long Revision);

    internal async Task<DateTimeOffset?> WatchLinkedChangesAsync(
        Func<CancellationToken, Task<bool>> enabled,
        Func<SubscriptionResult, string, Task> applied,
        CancellationToken ct,
        CancellationToken changed = default)
    {
        var state = Watchers.GetOrCreateValue(store);
        if (Interlocked.Exchange(ref state.Listening, 1) != 0)
        {
            return DateTimeOffset.UtcNow + LinkedChangeMonitor.NextRound;
        }

        try
        {
            if (!await enabled(ct).ConfigureAwait(false))
            {
                return null;
            }

            var listeners = await ListenersAsync(ct).ConfigureAwait(false);
            if (state.Offline.Count > 0)
            {
                var current = listeners.Select(RetryKey);
                state.Offline.IntersectWith(current);
            }

            if (listeners.Count == 0)
            {
                return null;
            }

            if (changed.IsCancellationRequested)
            {
                return DateTimeOffset.UtcNow;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var key in state.Retry.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            {
                state.Retry.Remove(key);
            }

            using var round = CancellationTokenSource.CreateLinkedTokenSource(ct, changed);
            round.CancelAfter(TimeSpan.FromSeconds(32));
            var jobs = new List<(Task<Notice?> Work, Listener Item)>();
            var visited = 0;
            while (visited < listeners.Count && jobs.Count < MaxListeners)
            {
                var item = listeners[(state.Next + visited++) % listeners.Count];
                var key = RetryKey(item);
                if (!state.Retry.ContainsKey(key))
                {
                    var job = ListenAsync(item, round.Token);
                    jobs.Add((job, item));
                }
            }

            state.Next = (state.Next + visited) % listeners.Count;
            var signals = new List<Notice>();
            try
            {
                while (jobs.Count > 0)
                {
                    var pending = jobs.Select(pair => pair.Work);
                    var job = await Task.WhenAny(pending).ConfigureAwait(false);
                    var index = jobs.FindIndex(pair => pair.Work == job);
                    var item = jobs[index].Item;
                    jobs.RemoveAt(index);
                    try
                    {
                        var notice = await job.ConfigureAwait(false);
                        if (!changed.IsCancellationRequested && item.Subscription.Personal is { State: "allowed" } personal)
                        {
                            var key = RetryKey(item);
                            if (state.Offline.Remove(key))
                            {
                                notice ??= new Notice(item, item.Known, personal.Version);
                            }
                        }

                        if (notice is not null && !changed.IsCancellationRequested)
                        {
                            signals.Add(notice);
                            if (signals.Count == 1)
                            {
                                round.CancelAfter(TimeSpan.FromMilliseconds(180));
                            }
                        }
                    }
                    catch (OperationCanceledException) when (round.IsCancellationRequested)
                    {
                        ct.ThrowIfCancellationRequested();
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException
                        or JsonException or CryptographicException or FormatException or ArgumentException or InvalidDataException or InvalidOperationException)
                    {
                        if (changed.IsCancellationRequested)
                        {
                            continue;
                        }

                        if (item.Subscription.Personal is null)
                        {
                            http.ReportChangeFailure(ex);
                        }
                        else
                        {
                            http.ReportPersonalFailure(ex);
                        }

                        var key = RetryKey(item);
                        if (item.Subscription.Personal?.State == "allowed")
                        {
                            state.Offline.Add(key);
                        }

                        var unsupported = ex is HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed };
                        state.Retry[key] = DateTimeOffset.UtcNow.AddSeconds(unsupported ? 300 : 25);
                    }
                }
            }
            finally
            {
                await round.CancelAsync().ConfigureAwait(false);
            }

            if (changed.IsCancellationRequested)
            {
                return DateTimeOffset.UtcNow;
            }

            foreach (var batch in signals.GroupBy(one => one.Listener.Subscription))
            {
                ct.ThrowIfCancellationRequested();
                var subscription = batch.Key;
                var notices = batch.ToArray();
                var result = await LockedAsync(() => ApplyNoticesAsync(subscription, notices, enabled, ct), ct).ConfigureAwait(false);
                if (subscription.Personal is not null || result.Updated > 0 || result.Added > 0 || result.Gone > 0)
                {
                    await applied(result, subscription.Name).ConfigureAwait(false);
                }

                if (!result.Ok)
                {
                    foreach (var notice in notices)
                    {
                        var key = RetryKey(notice.Listener);
                        state.Retry[key] = DateTimeOffset.UtcNow.AddSeconds(25);
                    }
                }
            }

            return NextDeadline(listeners, state.Retry);
        }
        finally
        {
            Volatile.Write(ref state.Listening, 0);
        }
    }

    private static DateTimeOffset NextDeadline(
        IReadOnlyList<Listener> listeners,
        Dictionary<string, DateTimeOffset> retries)
    {
        var now = DateTimeOffset.UtcNow;
        var due = DateTimeOffset.MaxValue;
        foreach (var listener in listeners)
        {
            var key = RetryKey(listener);
            var next = retries.TryGetValue(key, out var retry) ? retry : now + LinkedChangeMonitor.NextRound;
            if (listener.Subscription.Expires is { } expires && expires < next)
            {
                next = expires;
            }

            if (next < due)
            {
                due = next;
            }
        }

        return due;
    }

    private static string RetryKey(Listener listener) =>
        $"{listener.Subscription.Name}:{listener.Subscription.Url}:{listener.Source?.Member.ConfigName}:{listener.Entry?.Address}:{listener.Entry?.Server}:{listener.Source?.Nodes.Revision}:{listener.Known}";

    private async Task<List<Listener>> ListenersAsync(CancellationToken ct)
    {
        var listeners = new List<Listener>();
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        foreach (var subscription in subscriptions)
        {
            if (subscription.Fault.Length != 0 || subscription.Expires <= DateTimeOffset.UtcNow)
            {
                continue;
            }

            if (subscription.Personal is not null)
            {
                var personal = new Listener(subscription, subscription.Offered);
                listeners.Add(personal);
                continue;
            }

            var members = await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);
            var baseline = new FullBaseline(members, new(StringComparer.Ordinal));
            var missing = !members.Any(item => item.Present);
            var externalXray = false;
            var panel = subscription.FromHello;
            foreach (var member in members)
            {
                var name = member.ConfigName;
                var generation = ServerOfferStore.CacheGeneration(store, name);
                var text = await library.TextAsync(name, ct).ConfigureAwait(false);
                baseline.Configs[name] = (generation, text);
                missing |= member.Present && text is null;
                if (!member.Present || text is null)
                {
                    continue;
                }

                if (XrayClientProfile.IsConfig(text))
                {
                    externalXray = true;
                    var offered = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
                    panel |= offered.Subscription()?.Url == subscription.Url;
                    continue;
                }

                if (ConfigServices.Target(text) is not { } target)
                {
                    continue;
                }

                panel = true;
                var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
                if (offer.Subscription() is not { Fault.Length: 0 } linked || linked.Url != subscription.Url
                    || !offer.Features.TryGetValue(LinkedNodes.Access, out var raw)
                    || LinkedNodes.Read(offer, DateTimeOffset.UtcNow) is not { } nodes
                    || nodes.ServerKey != target.ServerKey || !Curve25519.IsKey(target.PrivateKey)
                    || nodes.ClientKey != Curve25519.PublicOf(target.PrivateKey))
                {
                    continue;
                }

                var mirrors = AuthorizedMirrors(nodes, raw, false);
                var key = RevisionKey(nodes);
                var held = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
                var source = new PublicSource(member, text, generation, nodes, key, offer, mirrors);
                foreach (var (entry, _) in mirrors)
                {
                    var known = KnownDigest(source, entry, held);
                    if (known.Length == 64 && known.All(char.IsAsciiHexDigitLower))
                    {
                        listeners.Add(new Listener(subscription, known, source, entry));
                    }
                }
            }

            var mixed = subscription.CacheScope.Length > 0 && SubscriptionCodec.IsMixed(subscription.Url);
            if ((!externalXray || panel || mixed) && Uri.TryCreate(subscription.Url, UriKind.Absolute, out var url)
                && url.Scheme == "https" && url.UserInfo.Length == 0 && url.Fragment.Length == 0
                && (mixed || SubscriptionCodec.Format(url).Length == 0)
                && !url.AbsolutePath.Contains("/xray-", StringComparison.Ordinal))
            {
                var tag = subscription.Revision;
                if (mixed)
                {
                    var feed = await SourceAsync(subscription, ct).ConfigureAwait(false);
                    if (feed is null)
                    {
                        continue;
                    }

                    missing |= feed.Scope != subscription.CacheScope;
                }
                var known = missing || tag.Length != 32 || !tag.All(char.IsAsciiHexDigitLower) ? new string('0', 32) : tag;
                listeners.Add(new Listener(subscription, known, Baseline: baseline));
            }
        }

        return listeners;
    }

    private static string RevisionKey(LinkedNodes nodes) =>
        string.Create(CultureInfo.InvariantCulture,
            $"profile-revision:{nodes.Issuer:D}:{nodes.Subscription}:{nodes.Member}:{nodes.Vpn}:{nodes.ClientKey}");

    private static string KnownDigest(PublicSource source, LinkedAccess entry, string? held)
    {
        var mark = held?.Split(':', 2);
        if (mark is [var prefix, var digest] && long.TryParse(prefix, CultureInfo.InvariantCulture, out var previous)
            && previous >= source.Nodes.Revision)
        {
            return digest;
        }

        if (source.Offer.Subscription() is { ConfigurationRevision.Length: 64 } offer
            && offer.ConfigurationRevision != ConfigurationRevision.Of(source.Before))
        {
            return new string('0', 64);
        }

        return entry.Baseline;
    }

    private async Task<Notice?> ListenAsync(Listener listener, CancellationToken ct)
    {
        if (listener.Source is not { } source || listener.Entry is not { } entry)
        {
            var subscription = listener.Subscription;
            if (subscription.Personal is { } personal)
            {
                var invitation = PersonalInvitation.Parse(personal.Invitation);
                var timeout = TimeSpan.FromSeconds(31);
                var client = await PersonalFeedClient.OpenAsync(http, store, invitation, subscription, timeout, ct).ConfigureAwait(false);
                var updated = personal.Retry || await client.WaitAsync(ct).ConfigureAwait(false);
                return updated ? new Notice(listener, listener.Known, personal.Version) : null;
            }

            var feed = await SourceAsync(subscription, ct).ConfigureAwait(false);
            if (feed is null || listener.Baseline is not { } baseline || !baseline.Members.SequenceEqual(feed.Members))
            {
                return null;
            }

            var index = feed.IndexAddress;
            using var head = new HttpRequestMessage(HttpMethod.Head, index);
            ConfigureRequest(head, feed, listener.Known);
            using var response = await http.ReadSubscriptionAsync(head, subscription.Pin, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return null;
            }

            response.EnsureSuccessStatusCode();
            var marker = Header(response, SubscriptionCodec.MarkHeader);
            if (response.StatusCode != HttpStatusCode.OK || marker != "1"
                || response.Headers.ETag is not { IsWeak: false, Tag.Length: 34 } tag)
            {
                throw new InvalidDataException("Unrecognized subscription change response");
            }

            var revision = tag.Tag[1..^1];
            return revision == listener.Known || !revision.All(char.IsAsciiHexDigitLower) ? null : new(listener, revision, 0);
        }

        var nodes = source.Nodes;
        if (LinkedProfileReader.Target(nodes, entry, DateTimeOffset.UtcNow) is not { } address)
        {
            return null;
        }

        var url = new Uri(address.AbsoluteUri + "/changes");
        var pass = JsonSerializer.SerializeToUtf8Bytes(entry.Pass, LinkedProfileReader.Json);
        var bytes = await http.ReadProfileAsync(url, pass, listener.Known, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (bytes is null || LinkedProfileReader.Target(nodes, entry, now) != address
            || JsonSerializer.Deserialize<SignedProfileData>(bytes, LinkedProfileReader.Json) is not { } proof
            || LinkedProfileReader.Verify<ProfileStamp>(proof, nodes) is not { Purpose: "profile-v1" or "profile-v2", Role: "subscriptions" } stamp
            || stamp.Issuer != nodes.Issuer || stamp.Subscription != nodes.Subscription
            || stamp.Member != nodes.Member || stamp.Vpn <= 0 || stamp.Digest.Length != 64
            || !stamp.Digest.All(char.IsAsciiHexDigitLower) || stamp.Digest == listener.Known
            || stamp.Revision < nodes.Revision && stamp.Digest != entry.Baseline
            || stamp.Revision < now.UtcTicks - TimeSpan.TicksPerDay
            || stamp.Revision > now.UtcTicks + 3 * TimeSpan.TicksPerMinute)
        {
            return null;
        }

        return new Notice(listener, stamp.Digest, stamp.Revision);
    }

    private async Task<SubscriptionResult> ApplyNoticesAsync(
        Subscription subscription,
        Notice[] notices,
        Func<CancellationToken, Task<bool>> enabled,
        CancellationToken ct)
    {
        if (!await IsCurrentAsync(subscription, ct).ConfigureAwait(false)
            || !await enabled(ct).ConfigureAwait(false))
        {
            return Stale();
        }

        if (subscription.Personal is not null)
        {
            var request = new PersonalRequest(subscription);
            return await SyncPersonalAsync(request, ct).ConfigureAwait(false);
        }

        var full = notices.FirstOrDefault(one => one.Listener.Source is null);
        if (full?.Listener.Baseline is { } baseline)
        {
            var snapshot = default(SubscriptionSnapshot);
            try
            {
                snapshot = await FetchOriginAsync(subscription, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (Offline(ex) || ex is IOException))
            {
                http.ReportChangeFailure(ex);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or WgConfigFormatException)
            {
                http.ReportChangeFailure(ex);
                return Stale();
            }

            if (snapshot is not null)
            {
                if (!snapshot.Marked || snapshot.Revision != full.Digest || snapshot.Configs.Count == 0)
                {
                    return Stale();
                }

                return await ApplyFullNoticeAsync(subscription, snapshot, baseline, enabled, ct).ConfigureAwait(false);
            }
        }

        var changed = new Dictionary<string, Notice>(StringComparer.Ordinal);
        foreach (var notice in notices.OrderByDescending(item => item.Revision))
        {
            if (notice.Listener.Source is not { } source || notice.Listener.Entry is not { } entry)
            {
                continue;
            }

            var name = source.Member.ConfigName;
            if (changed.TryGetValue(name, out var newer))
            {
                if (newer.Revision == notice.Revision && newer.Digest != notice.Digest)
                {
                    return Stale();
                }

                continue;
            }

            var held = await store.GetSettingAsync(source.Key, ct).ConfigureAwait(false);
            if (ServerOfferStore.CacheGeneration(store, name) != source.Generation
                || KnownDigest(source, entry, held) != notice.Listener.Known
                || held?.Split(':', 2) is [var prefix, _] && long.TryParse(prefix, CultureInfo.InvariantCulture, out var previous)
                    && previous >= notice.Revision)
            {
                continue;
            }

            changed.Add(name, notice);
        }

        if (changed.Count == 0)
        {
            return Stale();
        }

        var rewritten = new List<string>();
        var reconnect = new List<string>();
        var verification = new Verification(changed, enabled);
        var result = await UpdatePublicAsync(subscription, rewritten, reconnect, null, false, null, null, ct, verification).ConfigureAwait(false);
        return result ?? Stale();
    }

    private sealed record Verification(Dictionary<string, Notice> Changes, Func<CancellationToken, Task<bool>> Enabled);

    private async Task<bool> IsCurrentAsync(Subscription subscription, CancellationToken ct)
    {
        var current = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        return current.Any(item => item.Name == subscription.Name && item.Url == subscription.Url
            && item.Pin == subscription.Pin && item.Revision == subscription.Revision && item.Fault.Length == 0
            && (item.Expires is null || item.Expires > now));
    }

    private async Task<SubscriptionResult> ApplyFullNoticeAsync(
        Subscription subscription,
        SubscriptionSnapshot snapshot,
        FullBaseline baseline,
        Func<CancellationToken, Task<bool>> enabled,
        CancellationToken ct)
    {
        var name = subscription.Name;
        var members = await store.ListSubscriptionMembersAsync(name, ct).ConfigureAwait(false);
        var names = await library.NamesAsync(ct).ConfigureAwait(false);
        var texts = await TextsAsync(members, names, ct).ConfigureAwait(false);
        if (!members.SequenceEqual(baseline.Members) || baseline.Configs.Any(pair =>
                pair.Value.Text != texts.GetValueOrDefault(pair.Key)
                || pair.Value.Generation != ServerOfferStore.CacheGeneration(store, pair.Key)))
        {
            return Stale();
        }

        if (snapshot.Native)
        {
            if (!await enabled(ct).ConfigureAwait(false))
            {
                return Stale();
            }

            return await CommitNativeAsync(subscription, snapshot, ct).ConfigureAwait(false);
        }

        var plan = SubscriptionMerge.Plan(snapshot.Configs, members, names, texts);
        var changed = plan.Where(item => item.Kind != SubscriptionChangeKind.Gone).ToArray();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in changed)
        {
            try
            {
                ProfileImport.Validate(item.ConfText);
            }
            catch (WgConfigFormatException ex)
            {
                http.ReportChangeFailure(ex);
                return Stale();
            }

            var identity = SubscriptionMerge.KeyRemark(item.ConfText);
            if (identity.Length == 0 || !keys.Add(identity))
            {
                return Stale();
            }

            if (item.Kind == SubscriptionChangeKind.Update
                && (!texts.TryGetValue(item.ConfigName, out var before)
                    || SubscriptionMerge.KeyRemark(before) != identity
                    || ConfigurationRevision.Fields(before, item.ConfText).Contains("[peer]1.PresharedKey", StringComparer.OrdinalIgnoreCase)))
            {
                return Stale();
            }
        }

        if (changed.Length != snapshot.Configs.Count || !await enabled(ct).ConfigureAwait(false)
            || !await IsCurrentAsync(subscription, ct).ConfigureAwait(false)
            || !(await store.ListSubscriptionMembersAsync(name, ct).ConfigureAwait(false)).SequenceEqual(members))
        {
            return Stale();
        }

        var added = 0;
        var rewritten = new List<string>();
        var reconnect = new List<string>();
        foreach (var item in changed)
        {
            var config = item.ConfigName;
            var current = await library.TextAsync(config, ct).ConfigureAwait(false);
            if (current != texts.GetValueOrDefault(config)
                || baseline.Configs.TryGetValue(config, out var saved)
                    && saved.Generation != ServerOfferStore.CacheGeneration(store, config))
            {
                return new(added, rewritten.Count, 0, rewritten, "configuration-update-stale") { Reconnect = reconnect };
            }

            if (item.Kind == SubscriptionChangeKind.Add)
            {
                await library.AddAsync(config, item.ConfText, ct).ConfigureAwait(false);
                await ServerOfferStore.ResetAsync(store, config, CancellationToken.None).ConfigureAwait(false);
                added++;
            }
            else if (!SubscriptionMerge.SameText(current, item.ConfText))
            {
                await library.EditAsync(config, item.ConfText, ct).ConfigureAwait(false);
                rewritten.Add(config);
                if (current is null || !SubscriptionMerge.OnlyProxyOrderOrDefaultChanged(current, item.ConfText))
                {
                    reconnect.Add(config);
                    await ServerOfferStore.ResetAsync(store, config, CancellationToken.None).ConfigureAwait(false);
                }
            }

            await ConfigurationUpdates.ClearAsync(store, config, CancellationToken.None).ConfigureAwait(false);
            var member = new SubscriptionMember(name, item.Remark, config);
            await store.SaveSubscriptionMemberAsync(member, CancellationToken.None).ConfigureAwait(false);
            if (item.PreviousRemark.Length != 0 && item.PreviousRemark != item.Remark)
            {
                await store.RemoveSubscriptionMemberAsync(name, item.PreviousRemark, CancellationToken.None).ConfigureAwait(false);
            }
        }

        await CheckedAsync(subscription, snapshot, true, ct).ConfigureAwait(false);
        var profiles = changed.Select(change => (change.ConfigName, change.ConfText));
        await ApplyProxyCatalogsAsync(profiles, ct).ConfigureAwait(false);
        return new(added, rewritten.Count, 0, rewritten) { Reconnect = reconnect };
    }
}
