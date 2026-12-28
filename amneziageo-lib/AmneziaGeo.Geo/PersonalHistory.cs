using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal sealed class PersonalHistory
{
    private const int Capacity = 32;
    private Comparison? _pending;

    private sealed record Stamp(string State, long? Generation, string? Revision, int? Priority);

    private sealed record Comparison(
        PersonalManifest Manifest,
        PersonalSubscriptionState? Previous,
        Dictionary<Guid, Stamp> Profiles);

    internal static IReadOnlyList<PersonalHistoryEntry> Read(PersonalSubscriptionState state) =>
        JsonSerializer.Deserialize<PersonalHistoryEntry[]>(state.History) ?? [];

    internal static DateTimeOffset? LastSuccess(Subscription source) =>
        source.Personal?.LastSuccessAt ?? (source is { LastError.Length: 0, Personal.Retry: false } ? source.CheckedAt : null);

    internal void Begin(
        Subscription source,
        PersonalManifest? previous,
        IReadOnlyList<SubscriptionMember> before,
        PersonalManifest manifest)
    {
        var baseline = new Dictionary<Guid, Stamp>();
        if (previous is not null && source.Personal is { } held)
        {
            var rows = PersonalStatus.Profiles(source.Name, held, previous, before);
            var items = previous.Items.ToDictionary(item => item.Id);
            foreach (var row in rows)
            {
                var old = items.GetValueOrDefault(row.Id);
                baseline[row.Id] = Describe(row, old);
            }
        }

        _pending = new Comparison(manifest, source.Personal, baseline);
    }

    internal PersonalSubscriptionState Record(
        Subscription source,
        PersonalSubscriptionState state,
        IReadOnlyList<SubscriptionMember> members,
        IReadOnlyList<string> removed,
        DateTimeOffset now,
        bool failed)
    {
        var entries = Read(source.Personal!);
        var changes = new List<PersonalHistoryEntry>();
        var at = now.ToUnixTimeSeconds();
        if (_pending is { } delta)
        {
            if (state.State != delta.Previous?.State)
            {
                Add(state.State);
            }

            var profiles = PersonalStatus.Profiles(source.Name, state, delta.Manifest, members);
            var items = delta.Manifest.Items.ToDictionary(item => item.Id);
            var retired = removed.ToHashSet(StringComparer.Ordinal);
            foreach (var profile in profiles)
            {
                var item = items.GetValueOrDefault(profile.Id);
                var current = Describe(profile, item);
                var withdrawn = profile.State != "withdrawn" && retired.Contains(profile.Name);
                if (withdrawn || current != delta.Profiles.GetValueOrDefault(profile.Id))
                {
                    var name = Label(profile.Name);
                    if (withdrawn)
                    {
                        Add("withdrawn", name, profile.Protocol);
                    }

                    Add(profile.State, name, profile.Protocol);
                }
            }

            if (state.State == "allowed" && state.AppliedVersion > (delta.Previous?.AppliedVersion ?? 0))
            {
                Add("applied");
            }

            _pending = null;
        }

        var previous = entries.FirstOrDefault(entry => entry.Protocol.Length == 0 && entry.State is "failed" or "recovered");
        var wasFailed = previous?.State == "failed";
        if (failed && !wasFailed)
        {
            Add("failed");
        }
        else if (wasFailed && !state.Retry)
        {
            Add("recovered");
        }

        var success = state.Retry ? LastSuccess(source) : now;
        var history = source.Personal!.History;
        if (changes.Count > 0)
        {
            changes.Reverse();
            var recent = changes.Concat(entries).Take(Capacity);
            history = JsonSerializer.Serialize(recent);
        }

        return state with { LastSuccessAt = success, History = history };

        void Add(string status, string name = "", string protocol = "")
        {
            var entry = new PersonalHistoryEntry(at, state.Version, status, name, protocol);
            changes.Add(entry);
        }
    }

    private static Stamp Describe(PersonalProfileEntry profile, PersonalItem? item) =>
        new(profile.State, item?.Generation, item?.Revision, profile.Priority);

    private static string Label(string name) =>
        name.Length <= 96 && !name.Any(char.IsControl) && !name.Contains("://", StringComparison.Ordinal)
            && !name.Contains('#') ? name : string.Empty;
}
