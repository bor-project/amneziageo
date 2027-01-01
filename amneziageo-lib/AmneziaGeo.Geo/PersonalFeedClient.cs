using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal sealed record PersonalSnapshot(PersonalManifest Manifest, string Envelope, string Etag)
{
    public PersonalConfirmation? Confirmation { get; init; }

    public override string ToString() => Manifest.ToString();
}

/// <summary>
/// Читает индекс и файлы через подтверждённые адреса издателя.
/// </summary>
internal sealed class PersonalFeedClient
{
    private enum RequestKind
    {
        Profile,
        RoutedProfile,
        Index,
        Usage,
    }

    private static readonly TimeSpan UsageBudget = TimeSpan.FromSeconds(4);
    private readonly GeoHttp _http;
    private readonly IStateStore _store;
    private readonly PersonalInvitation _invitation;
    private readonly string _installation;
    private readonly TimeSpan _timeout;
    private PersonalTransport _transport;
    private Uri[] _addresses;
    private bool _refreshIndex;

    /// <summary>
    /// ctor
    /// </summary>
    private PersonalFeedClient(
        GeoHttp http,
        IStateStore store,
        PersonalInvitation invitation,
        string installation,
        TimeSpan timeout,
        PersonalSnapshot? cached)
    {
        _http = http;
        _store = store;
        _invitation = invitation;
        _installation = installation;
        _timeout = timeout;
        Cached = cached;
        _transport = new PersonalTransport(http, store, invitation, installation, cached?.Manifest.Mirrors);
        _addresses = Addresses(cached, invitation.Endpoint);
    }

    internal PersonalSnapshot? Cached { get; private set; }

    internal bool NeedsIndexRefresh { get; private set; }

    internal async Task<PersonalSnapshot?> ReadNewerAsync(
        PersonalSnapshot current,
        CancellationToken ct)
    {
        Cached = current;
        _refreshIndex = false;
        NeedsIndexRefresh = false;
        var next = await AttemptAsync(ReadIndexAsync, ct, RequestKind.Index).ConfigureAwait(false);
        return next.Manifest.Version > current.Manifest.Version ? next : null;
    }

    internal static async Task<PersonalFeedClient> OpenAsync(
        GeoHttp http,
        IStateStore store,
        PersonalInvitation invitation,
        Subscription? held,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var cached = default(PersonalSnapshot);
        if (held?.Personal is { } data)
        {
            cached = PersonalStatus.Restore(invitation, held, data);
        }

        var enroll = cached is null;
        var installation = await InstallationAsync(store, invitation, enroll, ct).ConfigureAwait(false);
        return new PersonalFeedClient(http, store, invitation, installation, timeout, cached)
        {
            _refreshIndex = held?.LastError == "configuration-update-stale",
        };
    }

    internal static async Task<string> InstallationAsync(
        IStateStore store,
        PersonalInvitation invitation,
        bool enroll,
        CancellationToken ct)
    {
        const string key = PersonalSubscriptionState.InstallationKey;
        var secret = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (secret is null && enroll)
        {
            var random = RandomNumberGenerator.GetBytes(32);
            var value = Convert.ToHexStringLower(random);
            await store.SetSettingAsync(key, value, ct).ConfigureAwait(false);
            secret = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        }

        if (secret is null || !SubscriptionCodec.IsRevision(secret, 64))
        {
            throw new InvalidOperationException("configuration-update-invalid");
        }

        var scope = $"{invitation.Issuer:D}\n{invitation.Subscription:D}\n{invitation.SigningKey}\n{invitation.Endpoint.Authority}";
        var input = Encoding.UTF8.GetBytes(scope);
        var seed = Convert.FromHexString(secret);
        var proof = HMACSHA256.HashData(seed, input);
        CryptographicOperations.ZeroMemory(seed);
        return Convert.ToHexStringLower(proof);
    }

    private Uri[] Addresses(PersonalSnapshot? snapshot, Uri preferred)
    {
        var mirrors = snapshot?.Manifest.Mirrors ?? [];
        var addresses = new List<Uri> { _invitation.Endpoint };
        foreach (var url in mirrors)
        {
            var address = new Uri(url);
            if (!addresses.Contains(address))
            {
                addresses.Add(address);
            }
        }

        if (addresses.Remove(preferred))
        {
            addresses.Insert(0, preferred);
        }

        return addresses.ToArray();
    }

    internal Task<PersonalSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Cached is { Confirmation: not null } pending && !_refreshIndex)
        {
            return Task.FromResult(pending);
        }

        return AttemptAsync(ReadIndexAsync, ct, RequestKind.Index);
    }

    private async Task<PersonalSnapshot> ReadIndexAsync(Uri endpoint, CancellationToken ct)
    {
        var previousTag = Cached?.Etag ?? string.Empty;
        var enroll = Cached is null;
        var condition = _refreshIndex ? string.Empty : previousTag;
        var response = await _transport.IndexAsync(endpoint, condition, enroll, ct).ConfigureAwait(false);
        var snapshot = Cached;
        if (response.Envelope is { } bytes)
        {
            var version = Cached?.Manifest.Version ?? 0;
            var manifest = PersonalCodec.Verify(_invitation, bytes, response.Etag, Cached?.Manifest.Device, version, previousTag);
            var envelope = Encoding.UTF8.GetString(bytes);
            snapshot = new PersonalSnapshot(manifest, envelope, response.Etag);
            if (manifest.State is "blocked" or "revoked" && endpoint != _invitation.Endpoint && Cached is { } previous)
            {
                var confirmation = new PersonalConfirmation(endpoint.AbsoluteUri, previous.Envelope);
                snapshot = snapshot with { Confirmation = confirmation };
            }
            _transport = new PersonalTransport(_http, _store, _invitation, _installation, manifest.Mirrors);
        }

        if (snapshot is null)
        {
            throw new InvalidOperationException("configuration-update-invalid");
        }

        _addresses = Addresses(snapshot, endpoint);
        return snapshot;
    }

    internal async Task<PersonalSubscriptionState> UsageAsync(
        PersonalManifest manifest,
        PersonalSubscriptionState state,
        CancellationToken ct)
    {
        if (manifest.State != "allowed")
        {
            return state with { UsageEnvelope = string.Empty, UsageStale = false };
        }

        var prior = PersonalStatus.RestoreUsage(state, manifest);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(UsageBudget);
        try
        {
            return await AttemptAsync(ReadAsync, limit.Token, RequestKind.Usage).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == "personal-usage-denied")
        {
            _http.ReportPersonalFailure(ex);
            return state with { UsageEnvelope = string.Empty, UsageStale = false };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException)
        {
            _http.ReportPersonalFailure(ex);
            ct.ThrowIfCancellationRequested();
            return state with { UsageStale = prior is not null };
        }

        async Task<PersonalSubscriptionState> ReadAsync(Uri endpoint, CancellationToken token)
        {
            var bytes = await _transport.UsageAsync(endpoint, token).ConfigureAwait(false);
            var usage = PersonalUsage.Read(manifest, bytes);
            if (usage is null || prior?.AsOfUtc is { } last && (usage.AsOfUtc is not { } at || at < last))
            {
                throw new InvalidOperationException("configuration-update-invalid");
            }

            if (prior is not null && usage.AsOfUtc == prior.AsOfUtc && usage.Complete == prior.Complete
                && usage.Total == prior.Total && usage.Current == prior.Current && usage.Profiles.SequenceEqual(prior.Profiles))
            {
                return state with { UsageStale = false };
            }

            var envelope = Encoding.UTF8.GetString(bytes);
            return state with { UsageEnvelope = envelope, UsageStale = false };
        }
    }

    internal Task<bool> WaitAsync(CancellationToken ct)
    {
        var tag = Cached?.Etag ?? throw new InvalidOperationException("configuration-update-invalid");
        return AttemptAsync((address, token) => _transport.WaitAsync(address, tag, token), ct, RequestKind.Index);
    }

    internal Task<byte[]> CatalogAsync(
        PersonalItem item,
        PersonalCatalogStamp stamp,
        CancellationToken ct) =>
        AttemptAsync((address, token) => _transport.CatalogAsync(address, item, stamp, token), ct, RequestKind.RoutedProfile);

    internal Task<byte[]> RoutesAsync(PersonalItem item, CancellationToken ct) =>
        AttemptAsync((address, token) => _transport.RoutesAsync(address, item, token), ct, RequestKind.RoutedProfile);

    internal Task<byte[]> FileAsync(PersonalItem item, CancellationToken ct)
    {
        var kind = item.Routes is null ? RequestKind.Profile : RequestKind.RoutedProfile;
        return AttemptAsync((address, token) => _transport.FileAsync(address, item, token), ct, kind);
    }

    internal Task ConfirmAsync(PersonalSnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Confirmation is { } confirmation)
        {
            return ConfirmWithdrawalAsync(snapshot, confirmation, ct);
        }

        return AttemptAsync(ReportAsync, ct);

        async Task<bool> ReportAsync(Uri address, CancellationToken token)
        {
            await _transport.ConfirmAsync(address, snapshot.Etag, snapshot.Manifest.Version, token).ConfigureAwait(false);
            return true;
        }
    }

    private async Task ConfirmWithdrawalAsync(
        PersonalSnapshot snapshot,
        PersonalConfirmation confirmation,
        CancellationToken ct)
    {
        var manifest = snapshot.Manifest;
        var bytes = Encoding.UTF8.GetBytes(confirmation.AuthorizationEnvelope);
        var digest = SubscriptionCodec.Digest(bytes);
        var tag = digest[..32];
        var prior = PersonalCodec.Verify(_invitation, bytes, tag, manifest.Device, 0, string.Empty);
        var addresses = prior.Mirrors.Select(url => new Uri(url));
        var endpoint = addresses.SingleOrDefault(url => url.AbsoluteUri == confirmation.Endpoint);
        if (manifest.State is not ("blocked" or "revoked") || prior.Version >= manifest.Version || endpoint is null)
        {
            throw new InvalidOperationException("configuration-update-invalid");
        }

        var authorized = new[] { endpoint.AbsoluteUri };
        var transport = new PersonalTransport(_http, _store, _invitation, _installation, authorized);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            await transport.ConfirmAsync(endpoint, snapshot.Etag, manifest.Version, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _http.ReportPersonalFailure(ex);
            throw new InvalidOperationException(SubscriptionEntry.ConnectionInterrupted);
        }
    }

    private async Task<T> AttemptAsync<T>(
        Func<Uri, CancellationToken, Task<T>> request,
        CancellationToken ct,
        RequestKind kind = RequestKind.Profile)
    {
        var readIndex = kind is RequestKind.Index or RequestKind.Usage;
        var perEndpoint = _timeout;
        if (kind == RequestKind.Usage)
        {
            var slice = UsageBudget / _addresses.Length;
            if (slice < perEndpoint)
            {
                perEndpoint = slice;
            }
        }

        var unavailable = false;
        var denied = 0;
        var failure = SubscriptionEntry.ConnectionInterrupted;
        foreach (var endpoint in _addresses)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(perEndpoint);
            try
            {
                return await request(endpoint, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _http.ReportPersonalFailure(ex);
            }
            catch (InvalidOperationException ex) when (!readIndex
                && ex.Message is "personal-http-404" or "personal-http-409" or "configuration-update-stale")
            {
                NeedsIndexRefresh = true;
                throw;
            }
            catch (InvalidOperationException ex) when (readIndex && ex.Message is "configuration-update-stale" or "configuration-update-invalid")
            {
                _http.ReportPersonalFailure(ex);
                failure = ex.Message;
            }
            catch (InvalidOperationException ex) when (kind == RequestKind.Index
                && ex.Message is SubscriptionEntry.PersonalUnavailable or SubscriptionEntry.PersonalRetryLater)
            {
                _http.ReportPersonalFailure(ex);
                if (failure is SubscriptionEntry.ConnectionInterrupted or SubscriptionEntry.PersonalUnavailable)
                {
                    failure = ex.Message;
                }
            }
            catch (InvalidOperationException ex) when (kind == RequestKind.Usage
                && ex.Message is "personal-http-404" or "personal-usage-denied")
            {
                denied++;
                _http.ReportPersonalFailure(ex);
            }
            catch (InvalidOperationException ex) when (ex.Message is SubscriptionEntry.ConnectionInterrupted or "personal-http-503")
            {
                _http.ReportPersonalFailure(ex);
                unavailable |= ex.Message == "personal-http-503";
            }
        }

        if (unavailable && kind == RequestKind.RoutedProfile)
        {
            NeedsIndexRefresh = true;
        }

        if (kind == RequestKind.Usage && denied == _addresses.Length)
        {
            throw new InvalidOperationException("personal-usage-denied");
        }

        throw new InvalidOperationException(failure);
    }
}
