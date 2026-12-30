using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private const int MaxFeedBytes = 16 * 1024 * 1024;

    private sealed record Source(
        Subscription Subscription,
        Uri Address,
        string Format,
        string Device,
        string Scope,
        IReadOnlyList<SubscriptionMember> Members)
    {
        internal Dictionary<string, (long Generation, string? Text)> ConfigsBefore { get; } = new(StringComparer.Ordinal);
        internal bool Authenticated => Device.Length > 0;
        internal bool Native => Format is "xray" or "xray-plain" or "mixed";
        public override string ToString() => Subscription.Name;
    }

    private sealed record Feed(
        byte[] Bytes,
        string Revision,
        bool Marked,
        string Title,
        int Hours,
        SubscriptionCodec.Usage? Usage);

    private async Task<Source?> SourceAsync(
        Subscription subscription,
        CancellationToken ct,
        Subscription? previous = null)
    {
        if (subscription.Personal is not null || PersonalInvitation.LooksLike(subscription.Url))
        {
            return null;
        }

        var address = new Uri(subscription.Url);
        var format = SubscriptionCodec.Format(address);
        var members = await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);
        var bound = members.Any(item => item.Present && item.Issuer.Length > 0 && item.SourceId.Length > 0);
        if (bound)
        {
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var held = subscriptions.SingleOrDefault(item => item.Name == subscription.Name);
            if (held is not { Fault.Length: 0 } || held.Pin != subscription.Pin
                || address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0
                || address.Fragment.Length != 0 || format is not ("mixed" or "xray"))
            {
                return null;
            }

            var trusted = previous is null
                ? held.Url == subscription.Url && held.FromHello == subscription.FromHello
                : held == previous && !subscription.FromHello && SubscriptionCodec.SameFeed(held.Url, subscription.Url);
            if (!trusted)
            {
                return null;
            }
        }

        var device = bound ? await XrayOrigin.HwidAsync(store, ct).ConfigureAwait(false) : string.Empty;
        var identity = $"{address.AbsoluteUri}\n{format}\n{subscription.Pin}\n{device}\nsettings-v1";
        var bytes = Encoding.UTF8.GetBytes(identity);
        var scope = SubscriptionCodec.Digest(bytes);
        var source = new Source(subscription, address, format, device, scope, members);
        if (source.Native)
        {
            foreach (var member in members.Where(one => one.Present || one.Profile is not null))
            {
                var generation = ServerOfferStore.CacheGeneration(store, member.ConfigName);
                var value = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                source.ConfigsBefore[member.ConfigName] = (generation, value);
            }
        }

        return source;
    }

    private static void ConfigureRequest(
        HttpRequestMessage request,
        Source source,
        string known = "")
    {
        request.Headers.TryAddWithoutValidation("Accept", "text/plain, application/json, */*");
        if (source.Native && request.RequestUri is { Scheme: "https" } uri && SubscriptionCodec.Format(uri) == "mixed")
        {
            request.Headers.Add(ProfilePolicy.Header, "v1");
        }

        if (source.Native && request.RequestUri is { Scheme: "https" })
        {
            request.Headers.Add("X-AmneziaGeo-Client", "1");
        }

        if (source.Device.Length > 0)
        {
            request.Headers.Add("X-Hwid", source.Device);
        }

        if (known.Length > 0)
        {
            var quoted = $"\"{known}\"";
            var condition = new EntityTagHeaderValue(quoted);
            request.Headers.IfNoneMatch.Add(condition);
        }
    }

    private async Task<Feed?> ReadFeedAsync(
        Source source,
        Uri address,
        CancellationToken ct,
        string known = "",
        string memberHash = "",
        bool requireMarker = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        ConfigureRequest(request, source, known);
        using var response = await http.ReadSubscriptionAsync(request, source.Subscription.Pin, ct).ConfigureAwait(false);
        var marker = Header(response, SubscriptionCodec.MarkHeader);
        var tag = response.Headers.ETag;
        var revision = tag?.Tag.Trim('"') ?? string.Empty;
        var marked = marker == "1";
        if (response.StatusCode == HttpStatusCode.NotModified && known.Length > 0 && marked
            && tag is { IsWeak: false } && revision == known)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentRange is not null
            || response.Content.Headers.ContentLength > MaxFeedBytes || requireMarker && !marked)
        {
            throw InvalidSnapshot();
        }

        var content = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (content.Length > MaxFeedBytes)
        {
            throw InvalidSnapshot();
        }

        if (marked)
        {
            var size = memberHash.Length == 0 ? 32 : 64;
            if (source.Native || requireMarker || revision.Length == size)
            {
                var computed = SubscriptionCodec.Digest(content);
                if (tag is not { IsWeak: false } || revision != computed[..size]
                    || memberHash.Length > 0 && memberHash != revision)
                {
                    throw StaleSnapshot();
                }
            }
        }

        var profile = Header(response, "Profile-Title");
        var interval = Header(response, "Profile-Update-Interval");
        var traffic = Header(response, "Subscription-Userinfo");
        var title = SubscriptionCodec.ParseTitle(profile) ?? string.Empty;
        var hours = SubscriptionCodec.ParseUpdateInterval(interval);
        var usage = SubscriptionCodec.ParseUsage(traffic);
        return new Feed(content, revision, marked, title, hours, usage);
    }

    private async Task<SubscriptionSnapshot> ReadAsync(
        Source source,
        bool conditional,
        CancellationToken ct)
    {
        var subscription = source.Subscription;
        var independentLinks = !source.Authenticated && source.Format is "xray" or "xray-plain";
        var known = conditional && source.Native && !independentLinks && source.Scope == subscription.CacheScope && !subscription.Stale
            && SubscriptionCodec.IsRevision(subscription.Revision, 32)
            && source.Members.All(member => !member.Present || source.ConfigsBefore[member.ConfigName].Text is not null)
            && source.Members.All(member => !member.Present || member.Profile is not null)
            ? subscription.Revision : string.Empty;
        var required = source.Authenticated || source.Format == "mixed" || subscription.CacheScope.Length > 0
            || source.Members.Any(member => member.Profile is not null);
        var feed = await ReadFeedAsync(source, source.Address, ct, known, requireMarker: required).ConfigureAwait(false);
        if (feed is null)
        {
            return new SubscriptionSnapshot([], "", 0, null, known, true)
            {
                Unchanged = true,
                ConfigsBefore = source.ConfigsBefore,
                Baseline = source.Members,
                CacheScope = source.Scope,
            };
        }

        if (!source.Native || !feed.Marked)
        {
            var text = Encoding.UTF8.GetString(feed.Bytes);
            if (LinkedProfileReader.IsPublic(text))
            {
                throw new InvalidOperationException(NeedsOriginal);
            }

            var configs = SubscriptionCodec.Parse(text).Select(WorkingProfile).ToArray();
            return new SubscriptionSnapshot(configs, feed.Title, feed.Hours, feed.Usage, feed.Revision, feed.Marked);
        }

        if (source.Format == "xray" && source.Authenticated && subscription.Offered.Length > 0
            && subscription.Offered != feed.Revision)
        {
            throw StaleSnapshot();
        }

        var manifestUrl = SubscriptionCodec.MixedAddress(source.Address);
        var manifest = source.Format == "mixed" ? feed
            : await ReadFeedAsync(source, manifestUrl, ct, requireMarker: true).ConfigureAwait(false) ?? throw InvalidSnapshot();
        var index = SubscriptionCodec.ReadManifest(manifestUrl, manifest.Bytes);
        return await ReadItemsAsync(source, feed, index, ct).ConfigureAwait(false);
    }

    private async Task<SubscriptionSnapshot> ReadItemsAsync(
        Source source,
        Feed feed,
        IReadOnlyList<SubscriptionItem> items,
        CancellationToken ct)
    {
        var subscribed = source.Members.Where(item => item.MemberId.Length > 0).ToDictionary(item => item.MemberId, StringComparer.Ordinal);
        var profiles = new List<SubscriptionProfile>();
        var configs = new List<VpnLinkCodec.Imported>();
        var remaining = MaxFeedBytes;
        var filtered = source.Subscription.FromHello && source.Authenticated;
        foreach (var item in items)
        {
            subscribed.TryGetValue(item.Id, out var previous);
            if (source.Format != "mixed" && item.Protocol != "xray" || filtered && previous is null)
            {
                continue;
            }

            var member = await ReadFeedAsync(source, item.Url, ct, memberHash: item.Revision, requireMarker: true)
                .ConfigureAwait(false) ?? throw InvalidSnapshot();
            remaining -= member.Bytes.Length;
            if (remaining < 0)
            {
                throw InvalidSnapshot();
            }

            var text = Encoding.UTF8.GetString(member.Bytes);
            var held = previous?.Profile ?? new SubscriptionProfile(item.Id, item.Position);
            var profile = held with { Position = item.Position };
            var selected = text;
            if (item.Protocol == "xray")
            {
                if (held.AnnouncedHash.Length > 0 && held.AnnouncedHash != item.Revision)
                {
                    throw StaleSnapshot();
                }

                var current = previous is null ? null : await library.TextAsync(previous.ConfigName, ct).ConfigureAwait(false);
                selected = SelectVariant(text, current, held.Allowed, item.Id, source.Address);
                var settings = NativeSettings(source, item, held);
                profile = profile with { Variants = text, NativeSettings = settings };
            }
            else if (!text.StartsWith("vpn://", StringComparison.Ordinal))
            {
                throw InvalidSnapshot();
            }

            var decoded = VpnLinkCodec.TryDecode(selected) ?? throw InvalidSnapshot();
            if (XrayClientProfile.IsConfig(decoded.ConfText) != (item.Protocol == "xray"))
            {
                throw InvalidSnapshot();
            }

            var imported = new VpnLinkCodec.Imported(decoded.ConfText, item.Name);
            profiles.Add(profile);
            configs.Add(imported);
        }

        if (configs.Count == 0 || filtered && subscribed.Keys.Except(profiles.Select(one => one.Id)).Any())
        {
            throw StaleSnapshot();
        }

        if (!filtered && source.Format is "xray" or "xray-plain")
        {
            var links = profiles.SelectMany(profile => profile.Variants.Split('\n')).Distinct(StringComparer.Ordinal);
            var plain = string.Join('\n', links);
            var bytes = Encoding.UTF8.GetBytes(plain);
            var representation = source.Format == "xray" ? Convert.ToBase64String(bytes) : plain;
            var expected = Encoding.UTF8.GetString(feed.Bytes);
            if (representation != expected)
            {
                throw StaleSnapshot();
            }
        }

        return new SubscriptionSnapshot(configs, feed.Title, feed.Hours, feed.Usage, feed.Revision, true)
        {
            Profiles = profiles,
            ConfigsBefore = source.ConfigsBefore,
            CacheScope = source.Scope,
            Baseline = source.Members,
        };
    }

    private static VpnLinkCodec.Imported WorkingProfile(VpnLinkCodec.Imported item)
    {
        if (!XrayLinkCodec.IsLink(item.ConfText))
        {
            return item;
        }

        XrayLinkCodec.TrySplitHello(item.ConfText, out var plain, out _);
        return new VpnLinkCodec.Imported(plain, item.Name);
    }

    private static string SelectVariant(
        string text,
        string? current,
        string allowed,
        string member,
        Uri publisher,
        PersonalManifest? manifest = null)
    {
        var links = text.Split('\n');
        if (links.Length is < 1 or > 4096 || text.Contains('\r'))
        {
            throw InvalidSnapshot();
        }

        var enabled = allowed.Length > 0 ? allowed.Split('\n').ToHashSet(StringComparer.Ordinal) : null;
        var previous = current is null ? string.Empty : XrayHelloVerifier.Fingerprint(current);
        var selected = default(string);
        foreach (var link in links)
        {
            if (!XrayLinkCodec.TryRead(link, out _))
            {
                throw InvalidSnapshot();
            }

            if (XrayLinkCodec.TrySplitHello(link, out _, out _))
            {
                var ticket = XrayHelloVerifier.ReadTicket(link);
                if (ticket is null || ticket.Member != member || publisher.Scheme != Uri.UriSchemeHttps
                    || !Uri.TryCreate(ticket.Address, UriKind.Absolute, out var address)
                    || address.IdnHost != publisher.IdnHost
                    || manifest is not null && (manifest.Issuer != ticket.Issuer || manifest.SigningKey != ticket.SigningKey))
                {
                    throw InvalidSnapshot();
                }
            }

            var hash = XrayHelloVerifier.Fingerprint(link);
            if (hash.Length == 0 || enabled is not null && !enabled.Contains(hash))
            {
                throw StaleSnapshot();
            }
            if (previous == hash)
            {
                selected = link;
            }
        }
        return selected ?? links[0];
    }

    private static InvalidOperationException InvalidSnapshot() => new("configuration-update-invalid");
    private static InvalidOperationException StaleSnapshot() => new("configuration-update-stale");
}
