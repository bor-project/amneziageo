using System.Runtime.CompilerServices;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public static partial class SubscriptionBinding
{
    private static readonly ConditionalWeakTable<IStateStore, SemaphoreSlim> Bindings = new();

    public static async Task<string?> FindSignedConfigAsync(
        IStateStore store,
        string? link,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? library = null)
    {
        var ticket = XrayHelloVerifier.ReadTicket(link);
        if (ticket is null)
        {
            return null;
        }

        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var candidates = members.Where(item => item.Present && item.MemberId == ticket.Member).ToArray();
        var issuer = ticket.Issuer.ToString("D");
        var matches = candidates.Where(item => item.Issuer == issuer && item.SourceId == ticket.Subscription).ToArray();
        if (matches.Length == 0)
        {
            matches = candidates.Where(item => item.Issuer.Length == 0 && item.SourceId.Length == 0
                && item.Variants.Split('\n').Any(value => XrayHelloVerifier.Fingerprint(value) == ticket.Fingerprint)).ToArray();
        }

        if (matches.Length != 0)
        {
            return matches.Length == 1 ? matches[0].ConfigName : null;
        }

        var names = library is null ? await store.ListConfigNamesAsync(ct).ConfigureAwait(false) : library.Keys;
        foreach (var name in names)
        {
            var text = library is null
                ? await store.GetConfigTextAsync(name, ct).ConfigureAwait(false)
                : library[name];
            if (text is null || !XrayClientProfile.IsConfig(text))
            {
                continue;
            }

            var original = await XrayOrigin.ReadAsync(store, name, ct, text).ConfigureAwait(false);
            if (original is not null && original.Issuer == ticket.Issuer && original.Subscription == ticket.Subscription
                && original.Member == ticket.Member && original.SigningKey == ticket.SigningKey)
            {
                return name;
            }
        }

        return null;
    }

    public static async Task<bool> BindXrayAsync(
        IStateStore store,
        string config,
        string? text,
        ServerOffer offer,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (!offer.Ours || offer.Subscription() is not { Fault.Length: 0 } source
            || !SubscriptionCodec.IsRevision(source.Revision, 32)
            || !SubscriptionCodec.IsRevision(source.ConfigurationRevision, 64)
            || !Uri.TryCreate(source.Url, UriKind.Absolute, out var address)
            || address.Scheme != Uri.UriSchemeHttps || address.UserInfo.Length != 0 || address.Fragment.Length != 0
            || SubscriptionCodec.Format(address) != "xray" || !offer.Features.TryGetValue("xrayProfile", out var raw)
            || raw.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var ticket = await XrayOrigin.ReadAsync(store, config, ct, text).ConfigureAwait(false) ?? XrayHelloVerifier.ReadTicket(text);
        if (ticket is null || !Matches(raw, ticket, out var allowed))
        {
            return false;
        }

        var gate = Bindings.GetValue(store, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var all = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var member = all.FirstOrDefault(one => one.ConfigName == config);
            var issuer = ticket.Issuer.ToString("D");
            if (all.Any(one => one.Present && one.ConfigName != config && one.Issuer == issuer
                && one.SourceId == ticket.Subscription && one.MemberId == ticket.Member))
            {
                return false;
            }

            var bound = all.FirstOrDefault(one => one.Issuer == issuer && one.SourceId == ticket.Subscription);
            var held = member is null
                ? subscriptions.FirstOrDefault(item => item.Name == bound?.Subscription)
                    ?? subscriptions.FirstOrDefault(item => SubscriptionCodec.SameFeed(item.Url, source.Url))
                : subscriptions.FirstOrDefault(item => item.Name == member.Subscription);
            if (held?.Personal is not null)
            {
                return false;
            }

            if (member is not null && (held is null || member.MemberId.Length > 0 && member.MemberId != ticket.Member
                || member.Issuer.Length > 0 && (member.Issuer != issuer || member.SourceId != ticket.Subscription)))
            {
                return false;
            }

            if (held is { FromHello: false } && !SubscriptionCodec.SameFeed(held.Url, source.Url))
            {
                return false;
            }

            var name = held?.Name ?? Unique(source.Url, subscriptions);
            var before = all.Where(one => one.Subscription == name).ToArray();
            if (before.Any(one => one.Issuer.Length > 0 && (one.Issuer != issuer || one.SourceId != ticket.Subscription)
                || one.ConfigName != config && one.MemberId == ticket.Member && one.Present))
            {
                return false;
            }

            var initial = member?.Profile?.InitialHash ?? string.Empty;
            var applied = member?.Profile?.AppliedHash ?? string.Empty;
            if (initial.Length == 0 && applied.Length == 0)
            {
                var imported = text ?? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(imported))
                {
                    return false;
                }

                initial = ConfigurationRevision.Of(imported);
            }

            var position = member?.Profile?.Position ?? before.Length;
            var sameOrigin = held is not null && SubscriptionCodec.SameFeed(held.Url, source.Url)
                && (!held.FromHello || held.Pin == source.Pin);
            var baseline = sameOrigin && member is { Present: true, Profile: { } prior }
                ? prior : new SubscriptionProfile(ticket.Member, position);
            var profile = baseline with
            {
                Issuer = issuer,
                SourceId = ticket.Subscription,
                NativeSettings = string.Empty,
                AnnouncedHash = source.ConfigurationRevision,
                InitialHash = initial,
                AppliedHash = applied,
                Allowed = allowed,
                Variants = member?.Variants ?? string.Empty,
            };
            var updated = new SubscriptionMember(name, ticket.Member, config) { Profile = profile };
            var manual = held is { FromHello: false };
            var url = manual ? held!.Url : source.Url;
            var changedSource = !sameOrigin || held?.Url != url || member is null
                || member.Issuer != issuer || member.SourceId != ticket.Subscription;
            var revision = changedSource ? string.Empty : held!.Revision;
            var announced = SubscriptionCodec.IsMixed(url) ? held?.Offered ?? string.Empty : source.Revision;
            var current = held ?? new Subscription(name, url, FromHello: true);
            var proposed = current with
            {
                Url = url,
                Pin = manual ? current.Pin : source.Pin,
                Fault = string.Empty,
                FaultDetail = string.Empty,
                Offered = announced,
                Revision = revision,
                CheckedAt = revision.Length == 0 ? null : current.CheckedAt,
                CacheScope = changedSource ? string.Empty : current.CacheScope,
                RoutingCatalogRevision = sameOrigin ? current.RoutingCatalogRevision : string.Empty,
                RoutingCatalogPayload = sameOrigin ? current.RoutingCatalogPayload : string.Empty,
            };
            if (updated == member && proposed == held)
            {
                return proposed.Revision.Length == 0 || proposed.Stale;
            }

            var others = before.Where(one => one.ConfigName != config && one.MemberId != ticket.Member);
            var retained = sameOrigin ? others : others.Select(WithoutRouting);
            var after = retained.Append(updated).ToArray();
            return await SubscriptionBatch.ReplaceAsync(store, held, proposed, before, after, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static SubscriptionMember WithoutRouting(SubscriptionMember member)
    {
        if (member.Profile is not { } profile)
        {
            return member;
        }

        var cleared = profile with
        {
            FileRevision = string.Empty,
            RouteRevision = string.Empty,
            RoutePayload = string.Empty,
            PresetIds = string.Empty,
            OnlyPresets = false,
        };
        return member with { Profile = cleared };
    }

    public static async Task<bool> UnbindXrayAsync(IStateStore store, string config, CancellationToken ct)
    {
        var gate = Bindings.GetValue(store, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var all = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var member = all.FirstOrDefault(item => item.ConfigName == config);
            if (member?.Profile is not { Issuer.Length: > 0 } profile)
            {
                return false;
            }

            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var held = subscriptions.SingleOrDefault(item => item.Name == member.Subscription);
            if (held is null || held.Personal is not null)
            {
                return false;
            }

            var before = all.Where(item => item.Subscription == held.Name).ToArray();
            var after = before.Where(item => item.ConfigName != config).ToList();
            if (!held.FromHello)
            {
                var manual = profile with
                {
                    Issuer = string.Empty,
                    SourceId = string.Empty,
                    AnnouncedHash = string.Empty,
                    Allowed = string.Empty,
                };
                var updated = member with { Profile = manual };
                after.Add(updated);
            }

            var next = after.Count == 0 ? null : held with { Offered = string.Empty, CacheScope = string.Empty };
            return await SubscriptionBatch.ReplaceAsync(store, held, next, before, after, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool Matches(JsonElement raw, XraySignedTicket ticket, out string allowed)
    {
        allowed = string.Empty;
        if (Read(raw, "issuer") != ticket.Issuer.ToString("D") || Read(raw, "node") != ticket.Node.ToString("D")
            || Read(raw, "profile") != ticket.Profile.ToString("D") || Read(raw, "subscription") != ticket.Subscription
            || Read(raw, "member") != ticket.Member || !raw.TryGetProperty("variants", out var variants)
            || variants.ValueKind != JsonValueKind.Array || variants.GetArrayLength() is < 1 or > 4096)
        {
            return false;
        }

        var values = new List<string>();
        foreach (var item in variants.EnumerateArray())
        {
            var digest = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (digest is null || !SubscriptionCodec.IsRevision(digest, 64))
            {
                return false;
            }
            values.Add(digest);
        }

        allowed = string.Join('\n', values);
        return true;
    }

    private static string? Read(JsonElement raw, string name)
    {
        return raw.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
