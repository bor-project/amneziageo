using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static void RestoreProfileErrors(PersonalRun run, PersonalManifest manifest)
    {
        if (run.Client.Cached is not { } cached || run.Current.Personal is not { } state)
        {
            return;
        }

        var errors = JsonSerializer.Deserialize<Dictionary<Guid, string>>(state.ItemErrors) ?? [];
        if (errors.Count == 0)
        {
            return;
        }

        var previous = cached.Manifest.Items.ToDictionary(item => item.Id);
        foreach (var item in manifest.Items)
        {
            if (errors.TryGetValue(item.Id, out var error) && previous.TryGetValue(item.Id, out var old)
                && item.Generation == old.Generation && item.Revision == old.Revision)
            {
                run.Errors[item.Id] = error;
            }
        }
    }

    private async Task<bool> ProfileIsCurrentAsync(
        PersonalItem item,
        IReadOnlyDictionary<string, SubscriptionMember> members,
        CancellationToken ct)
    {
        var key = item.Id.ToString("D");
        if (!members.TryGetValue(key, out var member) || !member.Present
            || member.Profile?.Personal is not { } access || member.Profile.Position != item.Order
            || access.Generation != item.Generation || access.Revision != item.Revision
            || access.Priority != item.Priority || access.PendingRevision.Length != 0
            || access.InstallingHash.Length != 0 || access.Error.Length != 0 || !CurrentRoutes(item, access)
            || !CurrentSettings(item, access))
        {
            return false;
        }

        var current = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
        return current is not null && MatchesBoundProfile(current, member.Profile, true, string.Empty);
    }

    private async Task<bool> ApplyPersonalAsync(PersonalRun run, PersonalManifest manifest, CancellationToken ct)
    {
        var complete = true;
        var selected = run.Request.RetryProfile?.ToString("D");
        var siblings = default(Dictionary<string, SubscriptionMember>);
        if (run.Request.Selective)
        {
            var installed = await store.ListSubscriptionMembersAsync(run.Current.Name, ct).ConfigureAwait(false);
            siblings = installed.ToDictionary(member => member.MemberId, StringComparer.Ordinal);
            selected ??= installed.SingleOrDefault(member => member.ConfigName == run.Request.Apply)?.MemberId;
        }

        if (!run.Request.Preview && manifest.Items.Any(item => item.LegacyMember is not null))
        {
            await AdoptProfilesAsync(run, manifest, selected, ct).ConfigureAwait(false);
        }

        foreach (var item in manifest.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.State != "ready")
            {
                complete = false;
                continue;
            }

            if (siblings is not null && item.Id.ToString("D") != selected)
            {
                complete = complete && await ProfileIsCurrentAsync(item, siblings, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                var applied = await SyncProfileAsync(run, manifest, item, ct).ConfigureAwait(false);
                complete &= applied;
            }
            catch (Exception ex) when (PersonalFailure(ex))
            {
                http.ReportPersonalFailure(ex);
                ct.ThrowIfCancellationRequested();
                complete = false;
                var reason = PersonalError(ex);
                run.Errors[item.Id] = reason;
                if (run.Error.Length == 0)
                {
                    run.Error = reason;
                }

                await RecordProfileErrorAsync(run.Current, item, reason, ct).ConfigureAwait(false);
            }
        }

        if (manifest.State == "allowed" && !run.Request.Preview)
        {
            var members = await store.ListSubscriptionMembersAsync(run.Current.Name, ct).ConfigureAwait(false);
            var profiles = await PersonalPrioritiesAsync(manifest, members, ct).ConfigureAwait(false);
            if ((siblings is null || complete) && library is IPersonalPriorities priorities)
            {
                await priorities.RecommendAsync(profiles, ct).ConfigureAwait(false);
            }

            if (library is IPersonalRecovery recovery && profiles.Count > 0)
            {
                var source = (manifest.Issuer, manifest.Subscription);
                await recovery.ResumeAsync(source, profiles, ct).ConfigureAwait(false);
            }
        }

        return complete;
    }

    private async Task<bool> SyncProfileAsync(
        PersonalRun run,
        PersonalManifest manifest,
        PersonalItem item,
        CancellationToken ct)
    {
        var source = run.Current;
        var before = await store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
        var key = item.Id.ToString("D");
        var prior = before.SingleOrDefault(member => member.MemberId == key);
        var profile = prior?.Profile;
        var access = profile?.Personal;
        var selected = run.Request.Apply;
        if (selected is not null && (prior is not { Present: true } || prior.ConfigName != selected))
        {
            throw StaleSnapshot();
        }

        var preview = run.Request.Preview;
        if (preview && prior is not { Present: true })
        {
            return false;
        }

        var name = prior?.ConfigName ?? await NewPersonalNameAsync(source, manifest, item, ct).ConfigureAwait(false);
        using var application = new RouteApplication(store, name);
        var generation = ServerOfferStore.CacheGeneration(store, name);
        var current = await library.TextAsync(name, ct).ConfigureAwait(false);
        if (preview && current is null)
        {
            return false;
        }

        run.Errors.Remove(item.Id);
        var available = prior is { Present: true } && current is not null;
        var interrupted = current is not null && access is { InstallingHash.Length: > 0 }
            && access.InstallingHash == ConfigurationRevision.Of(current);
        if (!interrupted && current is not null
            && (!available || profile is null || !MatchesBoundProfile(current, profile, true, string.Empty)))
        {
            throw StaleSnapshot();
        }

        var preserveOrder = access is { PreserveOrder: true } && access.Priority == item.Priority;
        var policy = ReadSettings(manifest, item, access);
        var previousPolicy = ProfilePolicy.Decode(access?.SettingsPayload);
        var settingsChanged = available && (policy is null ? previousPolicy is not null : !policy.SameContent(previousPolicy));
        var routes = await ReadRoutesAsync(run, item, access, ct).ConfigureAwait(false);
        var previousRoutes = access?.RoutePayload ?? string.Empty;
        var routesChanged = available && previousRoutes != routes
            && OfferedRoutes.Decode(previousRoutes)?.Revision != item.Routes?.Revision;
        if (access is not null && available && !interrupted
            && access.Generation == item.Generation && access.Revision == item.Revision)
        {
            if (preview && (access.Priority != item.Priority || profile!.Position != item.Order))
            {
                return false;
            }

            var kept = access with
            {
                InstallingHash = string.Empty,
                SettingsPayload = policy?.Encode() ?? string.Empty,
                RoutePayload = routes,
                Priority = item.Priority,
                PreserveOrder = preserveOrder,
                PendingFile = string.Empty,
                PendingRevision = string.Empty,
                PendingGeneration = 0,
                Error = string.Empty,
            };
            var updated = profile! with
            {
                Personal = kept,
                Position = item.Order,
                Issuer = manifest.Issuer.ToString("D"),
                SourceId = manifest.Subscription.ToString("D"),
            };
            if (updated != profile)
            {
                await SaveProfileAsync(source, before, name, updated, ct).ConfigureAwait(false);
                await ConfigurationUpdates.ClearAsync(store, name, ct).ConfigureAwait(false);
            }

            if (routesChanged || settingsChanged)
            {
                await RoutesChangedAsync(run, name, ct, settingsChanged).ConfigureAwait(false);
            }

            return true;
        }

        if (item.Protocol == "xray" && (!run.Request.AllowXray || !PersonalXrayEnabled))
        {
            throw new InvalidOperationException(XrayLinkCodec.ImportUnavailableMessageKey);
        }

        var file = await ReadPersonalFileAsync(run, item, access, ct).ConfigureAwait(false);
        var invitation = PersonalInvitation.Parse(source.Personal!.Invitation);
        var text = DecodePersonalFile(item, file, current, manifest, invitation.Endpoint);
        if (OfferedRoutes.Required(text) && item.Routes is not { State: "ready" })
        {
            throw InvalidSnapshot();
        }
        var needsEdit = !SubscriptionMerge.SameText(current, text);
        var coordinate = needsEdit && current is not null && RequiresCoordination(current, text);
        var hash = ConfigurationRevision.Of(text);
        if (name == selected)
        {
            var expected = run.Request.Expected;
            if (current is null || expected is null || expected.Revision != hash
                || expected.BaseRevision != ConfigurationRevision.Of(current))
            {
                throw StaleSnapshot();
            }
        }
        else if (needsEdit && current is not null
            && (preview || coordinate && library is IPersonalRuntime runtime && runtime.IsRunning(name)))
        {
            if (access is null || profile is null)
            {
                throw StaleSnapshot();
            }

            var draft = access with
            {
                PendingFile = file,
                PendingRevision = item.Revision!,
                PendingGeneration = item.Generation,
                Priority = item.Priority,
                PreserveOrder = preserveOrder,
                Error = string.Empty,
            };
            var staged = profile with { Personal = draft, Position = item.Order };
            await SaveProfileAsync(source, before, name, staged, ct).ConfigureAwait(false);
            await ConfigurationUpdates.SaveAsync(store, name, current, text, ct).ConfigureAwait(false);
            return false;
        }

        var replacement = InstalledProfile(manifest, item, text, file, hash, preserveOrder, routes, policy);
        if (needsEdit)
        {
            var reserved = prior ?? new SubscriptionMember(source.Name, key, name, false);
            var pending = available && access is not null ? access : replacement.Personal! with { Revision = string.Empty };
            var installing = pending with
            {
                InstallingHash = hash,
                PendingGeneration = item.Generation,
                PendingRevision = item.Revision!,
                PendingFile = file,
            };
            var reservation = profile ?? replacement with { AppliedHash = string.Empty, Variants = string.Empty };
            var provisional = reservation with { Personal = installing };
            var entry = reserved with { Profile = provisional };
            var writing = before.Where(one => one.MemberId != key).Append(entry).ToArray();
            if (!await SubscriptionBatch.ReplaceAsync(store, source, source, before, writing, ct).ConfigureAwait(false))
            {
                throw StaleSnapshot();
            }

            before = await store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
            if (!before.Contains(entry))
            {
                throw StaleSnapshot();
            }
        }

        var after = ReplaceMember(before, source.Name, name, replacement);
        var snapshot = new SubscriptionSnapshot([], source.Title, 0, null) { Baseline = before };
        snapshot.ConfigsBefore[name] = (generation, current);
        var edits = new List<CatalogEdit>();
        if (needsEdit)
        {
            var edit = new CatalogEdit(name, current, text);
            edits.Add(edit);
        }

        var plan = new CatalogPlan(after, edits, [], true) { AcceptedProfiles = [(name, text)] };
        var result = await WriteNativeAsync(source, source, snapshot, plan, ct).ConfigureAwait(false);
        if (!result.Ok)
        {
            throw StaleSnapshot();
        }

        run.Added += result.Added;
        run.Changed.AddRange(result.Rewritten);
        if (coordinate)
        {
            run.Reconnect.AddRange(result.Reconnect);
        }

        if (routesChanged || settingsChanged)
        {
            await RoutesChangedAsync(run, name, ct, settingsChanged).ConfigureAwait(false);
        }

        run.AppliedRequested |= name == selected;
        if (!needsEdit)
        {
            await ConfigurationUpdates.ClearAsync(store, name, ct).ConfigureAwait(false);
        }

        return true;
    }

    private static SubscriptionProfile InstalledProfile(
        PersonalManifest manifest,
        PersonalItem item,
        string text,
        string file,
        string hash,
        bool preserveOrder,
        string routes,
        ProfilePolicy? policy)
    {
        var key = item.Id.ToString("D");
        var identity = SubscriptionMerge.PersonalIdentity(text);
        var applied = new PersonalProfileState(item.Server, item.Protocol, item.Generation, item.Revision!, item.Priority)
        {
            CredentialHash = identity,
            PreserveOrder = preserveOrder,
            SettingsPayload = policy?.Encode() ?? string.Empty,
            RoutePayload = routes,
        };
        return new SubscriptionProfile(key, item.Order)
        {
            Issuer = manifest.Issuer.ToString("D"),
            SourceId = manifest.Subscription.ToString("D"),
            AppliedHash = hash,
            Variants = item.Protocol == "xray" ? file : string.Empty,
            Personal = applied,
        };
    }

    private static bool RequiresCoordination(string current, string next)
    {
        var fields = ConfigurationRevision.Fields(current, next);
        return ConfigurationRevision.RequiresCoordination(fields);
    }

    private static async Task<string> ReadPersonalFileAsync(
        PersonalRun run,
        PersonalItem item,
        PersonalProfileState? access,
        CancellationToken ct)
    {
        if (run.Files.Remove(item.Id, out var verified))
        {
            return verified;
        }

        if (access is { PendingFile.Length: > 0 } && access.PendingRevision == item.Revision
            && (access.PendingGeneration == 0 ? access.Generation : access.PendingGeneration) == item.Generation)
        {
            var draft = StrictUtf8.GetBytes(access.PendingFile);
            if (SubscriptionCodec.Digest(draft) == item.Revision)
            {
                return access.PendingFile;
            }
        }

        var bytes = await run.Client.FileAsync(item, ct).ConfigureAwait(false);
        run.Remaining -= bytes.Length;
        if (run.Remaining < 0)
        {
            throw InvalidSnapshot();
        }

        return StrictUtf8.GetString(bytes);
    }

    private static string DecodePersonalFile(
        PersonalItem item,
        string file,
        string? current,
        PersonalManifest manifest,
        Uri publisher)
    {
        var xray = item.Protocol == "xray";
        if (!xray && (!file.StartsWith("vpn://", StringComparison.Ordinal) || file.Any(char.IsWhiteSpace)))
        {
            throw InvalidSnapshot();
        }

        var member = $"xray-{item.Id:D}";
        var selected = xray ? SelectVariant(file, current, string.Empty, member, publisher, manifest) : file;
        var decoded = VpnLinkCodec.TryDecode(selected) ?? throw InvalidSnapshot();
        if (XrayClientProfile.IsConfig(decoded.ConfText) != xray)
        {
            throw InvalidSnapshot();
        }

        ProfileImport.Validate(decoded.ConfText);
        return decoded.ConfText;
    }

    private async Task<string> NewPersonalNameAsync(
        Subscription source,
        PersonalManifest manifest,
        PersonalItem item,
        CancellationToken ct)
    {
        var names = await library.NamesAsync(ct).ConfigureAwait(false);
        var taken = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        foreach (var member in members)
        {
            taken.Add(member.ConfigName);
        }

        var preferred = manifest.Items.Length == 1 ? source.Personal?.FirstName : null;
        var proposal = preferred ?? item.Name;
        var fallback = item.Id.ToString("D");
        var label = ProfileName(proposal, fallback);
        return SubscriptionMerge.Unique(label, taken);
    }

    private static SubscriptionMember[] ReplaceMember(
        IReadOnlyList<SubscriptionMember> before,
        string source,
        string name,
        SubscriptionProfile profile)
    {
        var member = new SubscriptionMember(source, profile.Id, name) { Profile = profile };
        return before.Where(one => one.MemberId != profile.Id).Append(member).ToArray();
    }

    private async Task SaveProfileAsync(
        Subscription source,
        IReadOnlyList<SubscriptionMember> before,
        string name,
        SubscriptionProfile profile,
        CancellationToken ct)
    {
        var after = ReplaceMember(before, source.Name, name, profile);
        if (!await SubscriptionBatch.ReplaceAsync(store, source, source, before, after, ct).ConfigureAwait(false))
        {
            throw StaleSnapshot();
        }
    }

    private async Task RecordProfileErrorAsync(
        Subscription source,
        PersonalItem item,
        string error,
        CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
        var key = item.Id.ToString("D");
        var member = members.SingleOrDefault(one => one.MemberId == key);
        if (member?.Profile?.Personal is { } access)
        {
            var failed = access with { Error = error };
            var profile = member.Profile with { Personal = failed };
            var updated = member with { Profile = profile };
            var after = members.Select(one => one == member ? updated : one).ToArray();
            await SubscriptionBatch.ReplaceAsync(store, source, source, members, after, ct).ConfigureAwait(false);
        }
    }
}
