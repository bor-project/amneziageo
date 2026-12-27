#if DEBUG
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    internal const string XrayMirrors = "xraySubscriptionMirrors";
    internal Func<string, string, CancellationToken, Task<ServerOffer>>? ReadXrayOffer { get; init; }

    private sealed record XrayMirror(string Type, long Revision, XrayMember[] Members);
    private sealed record XrayMember(string Key, string? Host = null, int? Port = null, string? Link = null);

    private static readonly JsonSerializerOptions MirrorJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
    };

    private async Task<XrayMirrorChange?> MockXrayChangeAsync(
        Subscription subscription,
        SubscriptionMember member,
        long generation,
        string before,
        CancellationToken ct)
    {
        var config = member.ConfigName;
        var offer = ReadXrayOffer is null
            ? await ServerOfferStore.ReadAsync(store, config, before, ct).ConfigureAwait(false)
            : await ReadXrayOffer(config, before, ct).ConfigureAwait(false);
        if (!offer.Ours || offer.Subscription() is not { Fault.Length: 0 } source
            || source.Url != subscription.Url || source.Pin != subscription.Pin
            || !offer.Features.TryGetValue(XrayMirrors, out var raw)
            || !raw.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array
            || entries.GetArrayLength() > 128 || !XrayLinkCodec.TryRead(before, out _))
        {
            return null;
        }

        var scope = $"{subscription.Url}\n{member.Remark}";
        var identity = ConfigurationRevision.Of(scope);
        var stampKey = $"xray-profile-revision:{identity}";
        var saved = await store.GetSettingAsync(stampKey, ct).ConfigureAwait(false);
        var parts = saved?.Split(':', 2);
        var minimum = long.TryParse(parts?[0], CultureInfo.InvariantCulture, out var revision) ? revision : 0;
        var latest = 0L;
        var after = default(string);
        var ambiguous = false;
        foreach (var entry in entries.EnumerateArray())
        {
            try
            {
                var mirror = entry.Deserialize<XrayMirror>(MirrorJson);
                if (mirror is not { Revision: > 0, Members.Length: > 0 and <= 4096 }
                    || mirror.Revision < latest || mirror.Revision < minimum)
                {
                    continue;
                }

                var candidate = XrayMemberText(mirror, member.Remark, before);
                if (candidate is null)
                {
                    continue;
                }

                if (mirror.Revision == latest)
                {
                    ambiguous |= candidate != after;
                    continue;
                }

                latest = mirror.Revision;
                after = candidate;
                ambiguous = false;
            }
            catch (JsonException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        if (after is null || ambiguous)
        {
            return null;
        }

        var digest = ConfigurationRevision.Of(after);
        var number = latest.ToString(CultureInfo.InvariantCulture);
        var stamp = $"{number}:{digest}";
        if (minimum == latest && stamp != saved)
        {
            return null;
        }

        return new XrayMirrorChange(member, generation, before, after, stampKey, stamp);
    }

    private static string? XrayMemberText(
        XrayMirror mirror,
        string remark,
        string before)
    {
        var selected = default(XrayMember);
        foreach (var item in mirror.Members)
        {
            if (item is null || item.Key != remark)
            {
                continue;
            }

            if (selected is not null)
            {
                return null;
            }

            selected = item;
        }

        if (mirror.Type == "own" && selected is { Host: null, Port: null, Link: { } link })
        {
            return XrayLinkCodec.Decode(link)?.ConfText;
        }

        if (mirror.Type != "trusted" || selected is not { Host: { Length: > 0 } host, Port: >= 1 and <= 65535, Link: null }
            || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            return null;
        }

        if (!XrayLinkCodec.TryReplaceAddress(before, host, selected.Port.Value, out var text))
        {
            return null;
        }

        return XrayLinkCodec.Decode(text)?.ConfText;
    }
}
#endif
