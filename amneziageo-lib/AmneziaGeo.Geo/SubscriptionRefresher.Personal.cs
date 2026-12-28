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
        ConfigurationUpdate? Expected = null);

    private sealed class PersonalRun
    {
        public required PersonalRequest Request { get; init; }
        public required PersonalFeedClient Client { get; init; }
        public required Subscription Current { get; set; }
        public int Added { get; set; }
        public Dictionary<Guid, string> Errors { get; } = [];
        public List<string> Changed { get; } = [];
        public List<string> Removed { get; } = [];
        public string Error { get; set; } = string.Empty;
        public bool AppliedRequested { get; set; }
        public int Remaining { get; set; } = MaxFeedBytes;

        public SubscriptionResult Result() => new(Added, Changed.Count, Removed.Count, Changed, Error)
        {
            PersonalName = Current.Name,
            Dropped = Removed,
        };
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

            var before = await store.ListSubscriptionMembersAsync(initial.Name, ct).ConfigureAwait(false);
            var withdrawn = CheckGenerations(held?.Personal, manifest, before);
            var data = new PersonalSubscriptionState(link, manifest.Device, manifest.Version, manifest.State, snapshot.Envelope)
            {
                AppliedVersion = held?.Personal?.AppliedVersion ?? 0,
                ReportedVersion = held?.Personal?.ReportedVersion ?? 0,
                FirstName = held is null ? request.SoleName : held.Personal?.FirstName,
                AppliedAt = held?.Personal?.AppliedAt,
                Withdrawals = JsonSerializer.Serialize(withdrawn),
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
                return Stale();
            }

            run.Current = updated;
            await WithdrawAsync(run, manifest, withdrawn, ct).ConfigureAwait(false);
            var complete = await ApplyPersonalAsync(run, manifest, ct).ConfigureAwait(false);
            await FinishPersonalAsync(run, snapshot, complete, ct).ConfigureAwait(false);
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

            if (known.SigningKey != invitation.SigningKey || known.Endpoint != invitation.Endpoint)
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
            var old = members.GetValueOrDefault(key)?.Profile?.Personal;
            if (item.Generation <= retired.GetValueOrDefault(item.Id)
                || old is not null && (old.Server != item.Server || old.Protocol != item.Protocol || item.Generation < old.Generation))
            {
                throw StaleSnapshot();
            }
        }

        return retired;
    }

    private async Task FinishPersonalAsync(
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
        var ready = complete && run.Error.Length == 0 && !run.Request.Preview
            && snapshot.Manifest.State is "allowed" or "blocked" or "revoked";
        if (ready && state.AppliedVersion != state.Version)
        {
            state = state with { AppliedVersion = state.Version, AppliedAt = DateTimeOffset.UtcNow, FirstName = null };
        }

        var confirm = ready && state.ReportedVersion != state.Version;
        var errors = JsonSerializer.Serialize(run.Errors);
        state = state with { Retry = confirm || run.Error.Length > 0, ItemErrors = errors };
        var saved = await RecordPersonalAsync(run, state, ct).ConfigureAwait(false);
        if (saved && confirm)
        {
            await run.Client.ConfirmAsync(snapshot, ct).ConfigureAwait(false);
            var reported = state with { ReportedVersion = state.Version, Retry = false };
            await RecordPersonalAsync(run, reported, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> RecordPersonalAsync(
        PersonalRun run,
        PersonalSubscriptionState state,
        CancellationToken ct)
    {
        var held = run.Current;
        var revision = state.AppliedVersion == state.Version ? held.Offered : held.Revision;
        var next = held with
        {
            Personal = state,
            LastError = run.Error,
            CheckedAt = DateTimeOffset.UtcNow,
            Revision = revision,
        };
        var members = await store.ListSubscriptionMembersAsync(held.Name, ct).ConfigureAwait(false);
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
        InvalidOperationException { Message: "configuration-update-stale" } => "configuration-update-stale",
        InvalidOperationException { Message: SubscriptionEntry.ConnectionInterrupted or "personal-http-429"
            or "personal-http-503" or "personal-http-404" or "personal-http-409" } => SubscriptionEntry.ConnectionInterrupted,
        IOException or UnauthorizedAccessException => "configuration-update-write-failed",
        _ => "configuration-update-invalid",
    };
}
