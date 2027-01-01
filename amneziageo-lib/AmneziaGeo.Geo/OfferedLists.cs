using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

/// <summary>
/// What taking the geo sources of a server did.
/// </summary>
/// <param name="Added">The sources the store held none of.</param>
/// <param name="Moved">The sources that took the address the server names.</param>
public sealed record TakenSources(IReadOnlyList<GeoSource> Added, IReadOnlyList<GeoSource> Moved)
{
    /// <summary>
    /// Nothing taken.
    /// </summary>
    public static TakenSources None { get; } = new([], []);

    /// <summary>
    /// Whether anything was taken.
    /// </summary>
    public bool Any => Added.Count > 0 || Moved.Count > 0;

    /// <summary>
    /// The sources whose files are to be fetched.
    /// </summary>
    public IReadOnlyList<GeoSource> Fetch => [.. Added, .. Moved];
}

/// <summary>
/// What taking the routing lists of a server did.
/// </summary>
/// <param name="Added">How many lists were added.</param>
/// <param name="Waiting">How many lists got a newer version that waits for the owner.</param>
/// <param name="InUse">The list put in use, null when none was.</param>
/// <param name="Taking">The lists the server keeps read-only whose newer version is to be taken at once.</param>
/// <param name="Marked">How many lists the server made read-only or let go of being so.</param>
public sealed record TakenPresets(int Added, int Waiting, long? InUse, IReadOnlyList<long>? Taking = null, int Marked = 0)
{
    /// <summary>
    /// Nothing taken.
    /// </summary>
    public static TakenPresets None { get; } = new(0, 0, null);

    /// <summary>
    /// The lists whose newer version is to be taken at once, none when there are none.
    /// </summary>
    public IReadOnlyList<long> TakeNow => Taking ?? [];

    /// <summary>
    /// Whether anything was taken.
    /// </summary>
    public bool Any => Added > 0 || Waiting > 0 || InUse is not null || TakeNow.Count > 0 || Marked > 0;
}

/// <summary>
/// The newer version of a routing list that waits for the owner, the way the commands of the agent take it.
/// </summary>
/// <param name="ListId">The routing list.</param>
/// <param name="Name">The name the list takes: the one of the version, unless another list carries it.</param>
/// <param name="Rules">The rules of the version, each led by what it does with the traffic.</param>
/// <param name="Exclusions">The exclusions the list keeps.</param>
/// <param name="AllUdp">Whether every UDP packet goes through the tunnel.</param>
/// <param name="Full">Whether everything goes through the tunnel but what goes directly.</param>
public sealed record WaitingList(long ListId, string Name, IReadOnlyList<string> Rules, string Exclusions, bool AllUdp, bool Full)
{
    /// <summary>
    /// The arguments of the command that saves the list.
    /// </summary>
    public IReadOnlyList<string> SaveArgs => [ListId.ToString(CultureInfo.InvariantCulture), Name, .. Rules];

    /// <summary>
    /// The arguments of the command that sets the traffic settings of the list.
    /// </summary>
    public IReadOnlyList<string> SettingsArgs =>
        [ListId.ToString(CultureInfo.InvariantCulture), Exclusions, AllUdp ? "on" : "off", Full ? "full" : "split", Full ? "on" : "off"];
}

/// <summary>
/// Puts in the store the geo sources and the routing lists a server of ours hands its clients.
/// </summary>
public static class OfferedLists
{
    private const int MaxSourceName = 32;

    private const int MaxTakenAddresses = 128;

    /// <summary>
    /// Adds, after the ones held, the sources the store holds none of at their address, and moves a source held under
    /// the name of the server to the address the server names, once per address. A source the owner removed comes
    /// back, so the lists of the server keep the keys they name.
    /// </summary>
    public static Task<TakenSources> TakeSourcesAsync(
        IStateStore store,
        IReadOnlyList<OfferedSource> offered,
        CancellationToken ct) =>
        TakeSourcesAsync(store, offered, null, ct);

    internal static async Task<TakenSources> TakeSourcesAsync(
        IStateStore store,
        IReadOnlyList<OfferedSource> offered,
        GeoConfigurator? catalog,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(offered);

        if (offered.Count == 0)
        {
            return TakenSources.None;
        }

        var held = (await store.ListGeoSourcesAsync(ct).ConfigureAwait(false)).ToList();
        var taken = Lines(await store.GetSettingAsync(StateKeys.OfferedSourceAddresses, ct).ConfigureAwait(false));
        var known = taken.Count;
        var project = await GeoDefaults.TakeProjectAsync(store, held, offered, ct).ConfigureAwait(false);
        var added = project.Added.ToList();
        var moved = project.Moved.ToList();
        foreach (var source in offered.Where(source => !GeoDefaults.IsProject(source)))
        {
            var existing = held.FindIndex(row => string.Equals(row.Url, source.Url, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                if (catalog is not null && held[existing].Kind == source.Kind)
                {
                    var current = held[existing];
                    var metadata = await store.GetGeoFileAsync(current.Name, ct).ConfigureAwait(false);
                    var mismatch = source.Digest.Length > 0 && !string.Equals(metadata?.Sha256, source.Digest, StringComparison.OrdinalIgnoreCase);
                    if (metadata is null || mismatch || !catalog.HasFile(current))
                    {
                        var replacement = source.Digest.Length > 0 ? current with { ExpectedSha256 = source.Digest } : current;
                        if (current != replacement)
                        {
                            await store.SaveGeoSourceAsync(replacement, ct).ConfigureAwait(false);
                            held[existing] = replacement;
                        }
                        moved.Add(replacement);
                    }
                }
                continue;
            }

            var same = catalog is null && Fits(source.Name) ? held.FindIndex(row => SameSource(row, source)) : -1;
            if (same >= 0)
            {
                var line = $"{source.Name}\t{source.Url}";
                if (!taken.Contains(line, StringComparer.OrdinalIgnoreCase))
                {
                    taken.Add(line);
                    var row = held[same] with { Url = source.Url, Pin = string.Empty, ExpectedSha256 = string.Empty };
                    await store.SaveGeoSourceAsync(row, ct).ConfigureAwait(false);
                    held[same] = row;
                    moved.Add(row);
                }

                continue;
            }

            var position = held.Count == 0 ? 1 : held.Max(row => row.Position) + 1;
            var name = Fits(source.Name) && !held.Exists(row => string.Equals(row.Name, source.Name, StringComparison.Ordinal))
                ? source.Name
                : GeoSourceNames.Free(held, source.Kind, position);
            var digest = catalog is null ? string.Empty : source.Digest;
            var fresh = new GeoSource(name, source.Kind, source.Url, position, ExpectedSha256: digest);
            await store.SaveGeoSourceAsync(fresh, ct).ConfigureAwait(false);
            held.Add(fresh);
            added.Add(fresh);
        }

        if (taken.Count != known)
        {
            await store.SetSettingAsync(StateKeys.OfferedSourceAddresses, string.Join('\n', taken.TakeLast(MaxTakenAddresses)), ct).ConfigureAwait(false);
        }

        return new TakenSources(added, moved);
    }

    /// <summary>
    /// Takes the routing lists a server hands out. A list the store knows by the identifier of the server keeps what
    /// it holds, and a newer version waits for the owner, or is to be taken at once when the server keeps the list
    /// read-only; a list the store holds none of is added, and put in use when the server marks it so and no list is
    /// in use; a list held under the name is tied to the list of the server. A server that names no identifiers has
    /// its lists added by name. A list the server makes read-only takes the version of the server when it holds
    /// another; a read-only list the server of the configuration no longer hands out becomes an ordinary one.
    /// </summary>
    public static Task<TakenPresets> TakePresetsAsync(
        IStateStore store,
        GeoConfigurator geo,
        string config,
        IReadOnlyList<OfferedPreset> offered,
        CancellationToken ct) =>
        TakePresetsAsync(store, geo, config, offered, false, ct);

    internal static async Task<TakenPresets> TakePresetsAsync(
        IStateStore store,
        GeoConfigurator geo,
        string config,
        IReadOnlyList<OfferedPreset> offered,
        bool catalog,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(geo);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(offered);

        if (offered.Count == 0)
        {
            if (catalog)
            {
                return TakenPresets.None;
            }

            var current = await store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
            var released = await ReleaseAsync(store, config, offered, current, ct).ConfigureAwait(false);

            return released == 0 ? TakenPresets.None : new TakenPresets(0, 0, null, Marked: released);
        }

        var lists = (await store.ListRoutingListsAsync(ct).ConfigureAwait(false)).ToList();
        var origins = (await store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false)).ToList();
        var names = new HashSet<string>(lists.Select(list => list.Name), StringComparer.Ordinal);
        var ids = new HashSet<long>(lists.Select(list => list.Id));
        var added = 0;
        var waiting = 0;
        var marks = 0;
        var inUse = default(long?);
        var taking = new List<long>();
        foreach (var preset in offered)
        {
            if (preset.Id.Length == 0)
            {
                if (names.Add(preset.Name))
                {
                    ids.Add(await AddListAsync(store, geo, preset.Name, preset.Rules, preset.AllUdp, preset.Full, string.Empty, ct).ConfigureAwait(false));
                    added++;
                }

                continue;
            }

            var version = preset with { Source = preset.Source.Length > 0 ? preset.Source : config };
            var when = preset.Updated ?? DateTimeOffset.MinValue;
            var at = origins.FindIndex(one => string.Equals(one.PresetId, preset.Id, StringComparison.Ordinal));
            if (at >= 0)
            {
                var origin = origins[at];
                var owner = catalog ? version.Source : config;
                var source = catalog ? version.Source : origin.Source;
                var marked = origin with { ReadOnly = preset.ReadOnly, Config = owner, Source = source };
                marks += marked.ReadOnly == origin.ReadOnly ? 0 : 1;
                if (when > Newest(origin) && lists.Find(list => list.Id == origin.ListId) is { } held)
                {
                    var same = await SameAsync(store, held, version, ct).ConfigureAwait(false);
                    marked = same ? marked with { Updated = when, Pending = null } : marked with { Pending = version };
                    waiting += same || preset.ReadOnly ? 0 : 1;
                }
                else if (marked is { ReadOnly: true, Pending: null } && !origin.ReadOnly
                    && lists.Find(list => list.Id == origin.ListId) is { } kept
                    && !await SameAsync(store, kept, version, ct).ConfigureAwait(false))
                {
                    // A list made read-only takes the version of its server in place of what the owner changed.
                    marked = marked with { Pending = version };
                }

                if (marked != origin)
                {
                    origins[at] = marked;
                    await store.SetRoutingListOriginAsync(marked, ct).ConfigureAwait(false);
                }

                if (marked is { ReadOnly: true, Pending: not null })
                {
                    taking.Add(marked.ListId);
                }

                continue;
            }

            // A list is told apart by the id of the server: a list held under the same name stays apart from it.
            names.Add(preset.Name);
            var id = await AddListAsync(store, geo, preset.Name, preset.Rules, preset.AllUdp, preset.Full, preset.Id, ct).ConfigureAwait(false);
            var assigned = catalog ? version.Source : config;
            var fresh = new RoutingListOrigin(id, preset.Id, version.Source, when, ReadOnly: preset.ReadOnly, Config: assigned);
            await store.SetRoutingListOriginAsync(fresh, ct).ConfigureAwait(false);
            origins.Add(fresh);
            ids.Add(id);
            added++;
            if (!catalog && preset.Default && !await InUseAsync(store, config, ids, ct).ConfigureAwait(false))
            {
                await ConfigRouting.SelectListAsync(store, config, id, ct).ConfigureAwait(false);
                inUse = id;
            }
        }

        if (!catalog)
        {
            marks += await ReleaseAsync(store, config, offered, origins, ct).ConfigureAwait(false);
        }

        return new TakenPresets(added, waiting, inUse, taking, marks);
    }

    /// <summary>
    /// Returns the refusal of a command that changes or removes a list the server keeps read-only, null for any other
    /// list; the command names the list first.
    /// </summary>
    public static async Task<IpcAck?> ReadOnlyRefusalAsync(IStateStore store, IReadOnlyList<string> args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(args);

        if (args.Count == 0
            || !long.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || id <= 0
            || await store.GetRoutingListOriginAsync(id, ct).ConfigureAwait(false) is not { ReadOnly: true } origin)
        {
            return null;
        }

        var name = (await store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false))?.Name ?? id.ToString(CultureInfo.InvariantCulture);

        return new IpcAck(false, IpcMessage.Key("Agent_RoutingListReadOnly", name, origin.Source));
    }

    // A read-only list the server of the configuration handed out last and no longer hands out becomes an ordinary one;
    // returns how many did.
    private static async Task<int> ReleaseAsync(
        IStateStore store,
        string config,
        IReadOnlyList<OfferedPreset> offered,
        IReadOnlyList<RoutingListOrigin> origins,
        CancellationToken ct)
    {
        var handed = offered.Select(preset => preset.Id).Where(id => id.Length > 0).ToHashSet(StringComparer.Ordinal);
        var released = 0;
        foreach (var origin in origins.Where(one => one.ReadOnly && !SubscriptionRoutingCatalog.Owns(one.PresetId)
            && string.Equals(one.Config, config, StringComparison.Ordinal) && !handed.Contains(one.PresetId)))
        {
            await store.SetRoutingListOriginAsync(origin with { ReadOnly = false }, ct).ConfigureAwait(false);
            released++;
        }

        return released;
    }

    /// <summary>
    /// Returns the newer version of a routing list that waits for the owner, null when the list holds the newest.
    /// </summary>
    public static async Task<WaitingList?> WaitingAsync(IStateStore store, long listId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);

        var origin = await store.GetRoutingListOriginAsync(listId, ct).ConfigureAwait(false);
        var lists = await store.ListRoutingListsAsync(ct).ConfigureAwait(false);
        if (origin?.Pending is not { } pending || lists.FirstOrDefault(list => list.Id == listId) is not { } held)
        {
            return null;
        }

        var settings = await store.GetRoutingSettingsAsync(listId, ct).ConfigureAwait(false);

        return new WaitingList(listId, pending.Name, pending.Rules, settings?.Exclusions ?? string.Empty, pending.AllUdp, pending.Full);
    }

    /// <summary>
    /// Records that a routing list took the version that waited for it.
    /// </summary>
    public static async Task SettleAsync(IStateStore store, long listId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);

        var origin = await store.GetRoutingListOriginAsync(listId, ct).ConfigureAwait(false);
        if (origin?.Pending is not { } pending)
        {
            return;
        }

        await store.SetRoutingListOriginAsync(
            origin with
            {
                Source = pending.Source.Length > 0 ? pending.Source : origin.Source,
                Updated = pending.Updated ?? origin.Updated,
                Pending = null,
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Adds a routing list with its rules and the way the rest of the traffic goes. Returns its number.
    /// </summary>
    public static async Task<long> AddListAsync(
        IStateStore store,
        GeoConfigurator geo,
        string name,
        IReadOnlyList<string> rules,
        bool allUdp,
        bool full,
        string uid,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(geo);

        var id = await geo.ApplyToRoutingListAsync(0, name, rules, uid, ct).ConfigureAwait(false);
        if (allUdp || full)
        {
            await store.SetRoutingSettingsAsync(new RoutingSettings(id, string.Empty, allUdp, full ? "full" : "split", full), ct).ConfigureAwait(false);
        }

        return id;
    }

    // A name the server gives a source is kept when it reads as one: lower-case letters, digits, dots and dashes.
    private static bool Fits(string name) =>
        name.Length is > 0 and <= MaxSourceName
        && char.IsAsciiLetterLower(name[0])
        && name.All(letter => char.IsAsciiLetterLower(letter) || char.IsAsciiDigit(letter) || letter is '.' or '-');

    private static bool SameSource(GeoSource row, OfferedSource source) =>
        string.Equals(row.Name, source.Name, StringComparison.Ordinal)
        && string.Equals(row.Kind, source.Kind, StringComparison.OrdinalIgnoreCase);

    private static List<string> Lines(string? text) =>
        [.. (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    // The time of the newest version of the server the list knows of: the one it holds or the one that waits.
    private static DateTimeOffset Newest(RoutingListOrigin origin) =>
        origin.Pending?.Updated is { } waiting && waiting > origin.Updated ? waiting : origin.Updated;

    private static async Task<bool> InUseAsync(IStateStore store, string config, HashSet<long> ids, CancellationToken ct) =>
        await ConfigRouting.SelectedListAsync(store, config, ct).ConfigureAwait(false) is { } selected && ids.Contains(selected);

    // Tells whether a list holds what a version of the server hands out.
    private static async Task<bool> SameAsync(IStateStore store, RoutingList list, OfferedPreset version, CancellationToken ct)
    {
        var settings = await store.GetRoutingSettingsAsync(list.Id, ct).ConfigureAwait(false);
        var offered = version.Rules.Select(GeoConfigurator.ParseRoleRule).OfType<GeoRule>().Select(GeoConfigurator.FormatWithRole);

        return string.Equals(list.Name, version.Name, StringComparison.Ordinal)
            && (settings?.AllUdp ?? false) == version.AllUdp
            && (settings?.UseGlobalProxy ?? false) == version.Full
            && list.Rules.Select(GeoConfigurator.FormatWithRole).SequenceEqual(offered, StringComparer.Ordinal);
    }

}
