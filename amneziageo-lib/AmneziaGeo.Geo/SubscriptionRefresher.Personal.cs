using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    internal bool PersonalXrayEnabled { get; init; } = true;

    private sealed record PersonalRequest(
        Subscription Source,
        string? SoleName = null,
        bool AllowXray = true,
        bool Preview = false,
        string? Apply = null,
        ConfigurationUpdate? Expected = null,
        Guid? RetryProfile = null)
    {
        public bool Selective => RetryProfile.HasValue || Apply is not null;
    }

    private sealed class PersonalRun
    {
        public required PersonalRequest Request { get; init; }
        public required PersonalFeedClient Client { get; init; }
        public required Subscription Current { get; set; }
        public PersonalRoutingCatalog? StagedCatalog { get; set; }
        public PersonalHistory History { get; } = new();
        public int Added { get; set; }
        public Dictionary<Guid, string> Errors { get; } = [];
        public Dictionary<Guid, string> Files { get; } = [];
        public List<string> Changed { get; } = [];
        public List<string> Reconnect { get; } = [];
        public List<string> Removed { get; } = [];
        public string Error { get; set; } = string.Empty;
        public bool AppliedRequested { get; set; }
        public bool Stored { get; set; }
        public int Remaining { get; set; } = MaxFeedBytes;

        public SubscriptionResult Result() => new(Added, Changed.Count, Removed.Count, Changed, Error)
        {
            PersonalName = Stored ? Current.Name : null,
            Reconnect = Reconnect,
            Dropped = Removed,
        };
    }

    internal async Task RefreshUsageAsync(Subscription held, CancellationToken ct)
    {
        if (held.Personal is not { State: "allowed" } state)
        {
            return;
        }

        var invitation = PersonalInvitation.Parse(state.Invitation);
        var client = await PersonalFeedClient.OpenAsync(http, store, invitation, held, _fetchTimeout, ct).ConfigureAwait(false);
        var manifest = client.Cached!.Manifest;
        var updated = await client.UsageAsync(manifest, state, ct).ConfigureAwait(false);
        if (updated != state)
        {
            await LockedAsync(SaveUsageAsync, ct).ConfigureAwait(false);
        }

        async Task<bool> SaveUsageAsync()
        {
            var members = await store.ListSubscriptionMembersAsync(held.Name, ct).ConfigureAwait(false);
            var next = held with { Personal = updated };
            return await SubscriptionBatch.ReplaceAsync(store, held, next, members, members, ct).ConfigureAwait(false);
        }
    }

    internal Task<SubscriptionResult> RetryProfileAsync(
        Subscription source,
        Guid id,
        CancellationToken ct)
    {
        var request = new PersonalRequest(source, RetryProfile: id);
        return LockedAsync(() => SyncPersonalAsync(request, ct), ct);
    }

    private async Task<SubscriptionResult> SyncPersonalAsync(PersonalRequest request, CancellationToken ct)
    {
        var run = default(PersonalRun);
        var source = request.Source;
        var link = source.Personal?.Invitation ?? source.Url;
        try
        {
            var invitation = PersonalInvitation.Parse(link);
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var held = FindPersonal(subscriptions, invitation);
            if (source.Personal is not null && held != source)
            {
                return Stale();
            }

            if (held is null && subscriptions.Any(one => one.Name == source.Name || one.Url == invitation.Endpoint.AbsoluteUri))
            {
                var message = IpcMessage.Key("Agent_SubscriptionNameTaken", source.Name);
                return new SubscriptionResult(0, 0, 0, [], message);
            }

            var client = await PersonalFeedClient.OpenAsync(http, store, invitation, held, _fetchTimeout, ct).ConfigureAwait(false);
            if (request.RetryProfile is { } selected && client.Cached?.Manifest.Items.Any(item => item.Id == selected) != true)
            {
                return Stale();
            }

            var initial = held ?? new Subscription(source.Name, invitation.Endpoint.AbsoluteUri);
            run = new PersonalRun { Request = request, Current = initial, Client = client };
            if (client.Cached is { } cached && held?.Personal is { Retry: true } previous)
            {
                var prior = Withdrawals(previous);
                await WithdrawAsync(run, cached.Manifest, prior, ct).ConfigureAwait(false);
            }

            var snapshot = await client.ReadAsync(ct).ConfigureAwait(false);
            var manifest = snapshot.Manifest;
            if (!request.AllowXray && held is null && manifest.Items.Length > 0
                && manifest.Items.All(item => item.Protocol == "xray"))
            {
                return new SubscriptionResult(0, 0, 0, [], XrayLinkCodec.ImportUnavailableMessageKey);
            }

            var automatic = !request.Selective && !request.Preview;
            var attempt = 0;
            while (true)
            {
                if (!await ApplySnapshotAsync(run, snapshot, link, ct).ConfigureAwait(false))
                {
                    return Stale();
                }

                var waiting = attempt > 0 && Pending(snapshot);
                if (!automatic || !client.NeedsIndexRefresh && !waiting)
                {
                    break;
                }

                var next = default(PersonalSnapshot);
                while (next is null && attempt < 3)
                {
                    attempt++;
                    var delay = TimeSpan.FromMilliseconds(350 * attempt);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                    next = await client.ReadNewerAsync(snapshot, ct).ConfigureAwait(false);
                }

                if (next is null)
                {
                    break;
                }

                snapshot = next;
                run.Error = string.Empty;
                run.Errors.Clear();
                run.Files.Clear();
            }

            if (request.RetryProfile is { } id && run.Error.Length == 0
                && !manifest.Items.Any(item => item.Id == id && item.State == "ready"))
            {
                run.Error = "configuration-update-stale";
            }

            return run.Result();
        }
        catch (Exception ex) when (PersonalFailure(ex))
        {
            http.ReportPersonalFailure(ex);
            ct.ThrowIfCancellationRequested();
            var reason = PersonalError(ex);
            if (run is null)
            {
                return new SubscriptionResult(0, 0, 0, [], reason);
            }

            run.Error = reason;
            if (run.Current.Personal is { } data)
            {
                var retry = data with { Retry = true };
                await RecordPersonalAsync(run, retry, ct).ConfigureAwait(false);
            }

            return run.Result();
        }
    }

    private static bool Pending(PersonalSnapshot snapshot) =>
        snapshot.Manifest.State == "allowed" && snapshot.Manifest.Items.Any(item => item.State == "pending");

    private async Task<bool> ApplySnapshotAsync(
        PersonalRun run,
        PersonalSnapshot snapshot,
        string link,
        CancellationToken ct)
    {
        var request = run.Request;
        var manifest = snapshot.Manifest;
        var initial = run.Current;
        var held = initial.Personal is null ? null : initial;
        var before = await store.ListSubscriptionMembersAsync(initial.Name, ct).ConfigureAwait(false);
        var withdrawn = CheckGenerations(held?.Personal, run.Client.Cached?.Manifest, manifest, before);
        RestoreProfileErrors(run, manifest);
        var priorUsage = manifest.State == "allowed" && snapshot.Etag == held?.Offered
            ? held.Personal : null;
        var data = new PersonalSubscriptionState(link, manifest.Device, manifest.Version, manifest.State, snapshot.Envelope)
        {
            AppliedVersion = held?.Personal?.AppliedVersion ?? 0,
            ReportedVersion = held?.Personal?.ReportedVersion ?? 0,
            PendingConfirmation = snapshot.Confirmation,
            FirstName = held is null ? request.SoleName : held.Personal?.FirstName,
            AppliedAt = held?.Personal?.AppliedAt,
            LastSuccessAt = PersonalHistory.LastSuccess(initial),
            History = held?.Personal?.History ?? "[]",
            RoutingCatalog = held?.Personal?.RoutingCatalog,
            UsageEnvelope = priorUsage?.UsageEnvelope ?? string.Empty,
            UsageStale = priorUsage?.UsageStale ?? false,
            Withdrawals = JsonSerializer.Serialize(withdrawn),
            ItemErrors = JsonSerializer.Serialize(run.Errors),
            Retry = true,
        };
        var updated = initial with
        {
            Title = manifest.Title,
            Offered = snapshot.Etag,
            CheckedAt = DateTimeOffset.UtcNow,
            Personal = data,
        };
        if (!await SubscriptionBatch.ReplaceAsync(store, held, updated, before, before, ct).ConfigureAwait(false))
        {
            return false;
        }

        run.History.Begin(initial, run.Client.Cached?.Manifest, before, manifest);
        run.Current = updated;
        run.Stored = true;
        await WithdrawAsync(run, manifest, withdrawn, ct).ConfigureAwait(false);
        var complete = await StageCatalogAsync(run, manifest, ct).ConfigureAwait(false);
        if (complete)
        {
            complete = await ApplyPersonalAsync(run, manifest, ct).ConfigureAwait(false);
        }
        return await FinishPersonalAsync(run, snapshot, complete, ct).ConfigureAwait(false);
    }

    private static Subscription? FindPersonal(IReadOnlyList<Subscription> subscriptions, PersonalInvitation invitation)
    {
        foreach (var item in subscriptions)
        {
            if (item.Personal is not { } state)
            {
                continue;
            }

            var known = PersonalInvitation.Parse(state.Invitation);
            if (known.Subscription != invitation.Subscription || known.Issuer != invitation.Issuer)
            {
                continue;
            }

            if (known.SigningKey != invitation.SigningKey)
            {
                throw InvalidSnapshot();
            }
            if (known.Protocol != invitation.Protocol && known.Protocol is not null && invitation.Protocol is not null)
            {
                continue;
            }
            if (known.Endpoint != invitation.Endpoint)
            {
                throw InvalidSnapshot();
            }

            return item;
        }

        return null;
    }

    private static Dictionary<Guid, long> Withdrawals(PersonalSubscriptionState state) =>
        JsonSerializer.Deserialize<Dictionary<Guid, long>>(state.Withdrawals) ?? throw InvalidSnapshot();

    private static Dictionary<Guid, long> CheckGenerations(
        PersonalSubscriptionState? previous,
        PersonalManifest? trusted,
        PersonalManifest manifest,
        IReadOnlyList<SubscriptionMember> before)
    {
        var retired = previous is null ? new Dictionary<Guid, long>() : Withdrawals(previous);
        foreach (var row in manifest.Revoked)
        {
            var seen = retired.GetValueOrDefault(row.Id);
            retired[row.Id] = Math.Max(seen, row.Generation);
        }

        var members = before.ToDictionary(member => member.MemberId, StringComparer.Ordinal);
        if (manifest.State is "blocked" or "revoked")
        {
            foreach (var member in before)
            {
                var id = Guid.Parse(member.MemberId);
                var seen = retired.GetValueOrDefault(id);
                var generation = member.Profile?.Personal?.Generation ?? 0;
                retired[id] = Math.Max(seen, generation);
            }
        }

        foreach (var item in manifest.Items)
        {
            var key = item.Id.ToString("D");
            var profile = members.GetValueOrDefault(key)?.Profile;
            if (item.Generation <= retired.GetValueOrDefault(item.Id)
                || profile?.Personal is { } old && (!MatchesPersonalSource(profile, trusted, manifest, item)
                    || old.Server != item.Server || old.Protocol != item.Protocol || item.Generation < old.Generation))
            {
                throw StaleSnapshot();
            }
        }

        return retired;
    }

    private static bool MatchesPersonalSource(
        SubscriptionProfile profile,
        PersonalManifest? trusted,
        PersonalManifest manifest,
        PersonalItem item)
    {
        var namedIssuer = !string.IsNullOrEmpty(profile.Issuer);
        var namedSubscription = !string.IsNullOrEmpty(profile.SourceId);
        if (namedIssuer && (!Guid.TryParse(profile.Issuer, out var issuer) || issuer != manifest.Issuer)
            || namedSubscription && (!Guid.TryParse(profile.SourceId, out var subscription) || subscription != manifest.Subscription))
        {
            return false;
        }

        return namedIssuer && namedSubscription
            || trusted is not null && trusted.Issuer == manifest.Issuer && trusted.Subscription == manifest.Subscription
                && trusted.Device == manifest.Device && trusted.Items.Any(prior => prior.Id == item.Id
                    && prior.Server == item.Server && prior.Protocol == item.Protocol);
    }

    private async Task<bool> FinishPersonalAsync(
        PersonalRun run,
        PersonalSnapshot snapshot,
        bool complete,
        CancellationToken ct)
    {
        if (run.Request.Apply is not null && !run.AppliedRequested)
        {
            run.Error = "configuration-update-stale";
        }

        var state = run.Current.Personal!;
        var catalogPending = snapshot.Manifest.RoutingCatalog is { } advertised && run.StagedCatalog?.Stamp != advertised;
        var ready = complete && !catalogPending && run.Errors.Count == 0 && run.Error.Length == 0 && !run.Request.Preview
            && snapshot.Manifest.State is "allowed" or "blocked" or "revoked";
        if (ready)
        {
            state = state with { RoutingCatalog = run.StagedCatalog };
            if (state.AppliedVersion != state.Version)
            {
                state = state with { AppliedVersion = state.Version, AppliedAt = DateTimeOffset.UtcNow, FirstName = null };
            }
        }

        var confirm = ready && state.ReportedVersion != state.Version;
        var errors = JsonSerializer.Serialize(run.Errors);
        var retry = confirm || run.Error.Length > 0 || run.Errors.Count > 0 || catalogPending && !run.Request.Preview;
        state = state with { Retry = retry, ItemErrors = errors };
        if (!run.Request.Selective && !run.Request.Preview)
        {
            state = await run.Client.UsageAsync(snapshot.Manifest, state, ct).ConfigureAwait(false);
        }

        var saved = await RecordPersonalAsync(run, state, ct).ConfigureAwait(false);
        if (!saved || !confirm)
        {
            return saved;
        }

        try
        {
            await run.Client.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (run.Client.NeedsIndexRefresh)
        {
            http.ReportPersonalFailure(ex);
            ct.ThrowIfCancellationRequested();
            run.Error = PersonalError(ex);
            return await RecordPersonalAsync(run, state, ct).ConfigureAwait(false);
        }

        var reported = state with { ReportedVersion = state.Version, PendingConfirmation = null, Retry = false };
        return await RecordPersonalAsync(run, reported, ct).ConfigureAwait(false);
    }

    private async Task<bool> RecordPersonalAsync(
        PersonalRun run,
        PersonalSubscriptionState state,
        CancellationToken ct)
    {
        var held = run.Current;
        var revision = state.AppliedVersion == state.Version ? held.Offered : held.Revision;
        var members = await store.ListSubscriptionMembersAsync(held.Name, ct).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var failed = run.Error.Length > 0 && run.Errors.Count == 0;
        var recorded = run.History.Record(held, state, members, run.Removed, now, failed);
        var next = held with
        {
            Personal = recorded,
            LastError = run.Error,
            CheckedAt = now,
            Revision = revision,
        };
        if (!await SubscriptionBatch.ReplaceAsync(store, held, next, members, members, ct).ConfigureAwait(false))
        {
            run.Error = "configuration-update-stale";
            return false;
        }

        run.Current = next;
        return true;
    }

    private static bool PersonalFailure(Exception error) => error is InvalidOperationException or WgConfigFormatException
        or IOException or InvalidDataException or FormatException or ArgumentException or JsonException or UnauthorizedAccessException;

    private static string PersonalError(Exception error) => error switch
    {
        InvalidOperationException { Message: XrayLinkCodec.ImportUnavailableMessageKey } => XrayLinkCodec.ImportUnavailableMessageKey,
        InvalidOperationException { Message: SubscriptionEntry.AdoptionConflict } => SubscriptionEntry.AdoptionConflict,
        InvalidOperationException { Message: "configuration-update-stale" } => "configuration-update-stale",
        InvalidOperationException { Message: SubscriptionEntry.PersonalUnavailable } => SubscriptionEntry.PersonalUnavailable,
        InvalidOperationException { Message: SubscriptionEntry.PersonalRetryLater } => SubscriptionEntry.PersonalRetryLater,
        InvalidOperationException { Message: SubscriptionEntry.ConnectionInterrupted or "personal-http-429"
            or "personal-http-503" or "personal-http-404" or "personal-http-409" } => SubscriptionEntry.ConnectionInterrupted,
        IOException or UnauthorizedAccessException => "configuration-update-write-failed",
        _ => "configuration-update-invalid",
    };
}
