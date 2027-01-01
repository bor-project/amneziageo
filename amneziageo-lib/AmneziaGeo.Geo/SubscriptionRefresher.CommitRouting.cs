using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static void KeepPresetAssignments(
        IReadOnlyList<SubscriptionMember> before,
        List<SubscriptionMember> after)
    {
        var baseline = before.Where(row => row.Present).ToDictionary(row => row.ConfigName, StringComparer.Ordinal);
        for (var index = 0; index < after.Count; index++)
        {
            var member = after[index];
            if (!member.Present || member.Profile is not { } current)
            {
                continue;
            }

            baseline.TryGetValue(member.ConfigName, out var previous);
            var prior = previous?.Profile;
            var kept = current with
            {
                PresetIds = prior?.PresetIds ?? string.Empty,
                OnlyPresets = prior?.OnlyPresets == true,
            };
            after[index] = member with { Profile = kept };
        }
    }

    private async Task<SubscriptionResult> WithRoutingAsync(
        SubscriptionResult result,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after,
        bool catalogChanged,
        CancellationToken ct)
    {
        var baseline = before.Where(row => row.Present).ToDictionary(row => row.ConfigName, StringComparer.Ordinal);
        var changed = new HashSet<string>(result.Rewritten, StringComparer.Ordinal);
        var reconnect = result.Reconnect.ToList();
        var updated = result.Rewritten.ToList();
        foreach (var member in after)
        {
            var name = member.ConfigName;
            if (!member.Present || member.Profile is not { } profile || reconnect.Contains(name)
                || !baseline.TryGetValue(name, out var previous))
            {
                continue;
            }

            var prior = previous.Profile;
            var network = NetworkChanged(prior?.RoutePayload ?? string.Empty, profile.RoutePayload);
            var presets = (prior?.PresetIds ?? string.Empty) != profile.PresetIds
                || (prior?.OnlyPresets ?? false) != profile.OnlyPresets
                || catalogChanged && profile.PresetIds.Length > 0 && profile.PresetIds != "[]";
            if (!network && !presets)
            {
                continue;
            }

            if (changed.Add(name))
            {
                updated.Add(name);
            }

            if (network && await RouteApplication.AffectsTunnelAsync(store, name, ct).ConfigureAwait(false))
            {
                reconnect.Add(name);
            }
        }

        return result with { Updated = updated.Count, Rewritten = updated, Reconnect = reconnect };
    }

    private static bool NetworkChanged(string previous, string current)
    {
        if (previous == current)
        {
            return false;
        }

        var before = OfferedRoutes.Decode(previous);
        var after = OfferedRoutes.Decode(current);
        return before?.Revision != after?.Revision;
    }
}
