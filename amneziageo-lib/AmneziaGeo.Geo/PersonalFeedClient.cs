using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal sealed record PersonalSnapshot(PersonalManifest Manifest, string Envelope, string Etag)
{
    public override string ToString() => Manifest.ToString();
}

/// <summary>
/// Читает индекс и файлы через подтверждённые адреса издателя.
/// </summary>
internal sealed class PersonalFeedClient
{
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

    internal PersonalSnapshot? Cached { get; }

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

    private static async Task<string> InstallationAsync(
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

    internal Task<PersonalSnapshot> ReadAsync(CancellationToken ct) => AttemptAsync(ReadIndexAsync, ct, index: true);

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
            _transport = new PersonalTransport(_http, _store, _invitation, _installation, manifest.Mirrors);
        }

        if (snapshot is null)
        {
            throw new InvalidOperationException("configuration-update-invalid");
        }

        _addresses = Addresses(snapshot, endpoint);
        return snapshot;
    }

    internal Task<bool> WaitAsync(CancellationToken ct)
    {
        var tag = Cached?.Etag ?? throw new InvalidOperationException("configuration-update-invalid");
        return AttemptAsync((address, token) => _transport.WaitAsync(address, tag, token), ct, index: true);
    }

    internal Task<byte[]> FileAsync(PersonalItem item, CancellationToken ct) =>
        AttemptAsync((address, token) => _transport.FileAsync(address, item, token), ct);

    internal Task ConfirmAsync(PersonalSnapshot snapshot, CancellationToken ct)
    {
        return AttemptAsync(ReportAsync, ct);

        async Task<bool> ReportAsync(Uri address, CancellationToken token)
        {
            await _transport.ConfirmAsync(address, snapshot.Etag, snapshot.Manifest.Version, token).ConfigureAwait(false);
            return true;
        }
    }

    private async Task<T> AttemptAsync<T>(
        Func<Uri, CancellationToken, Task<T>> request,
        CancellationToken ct,
        bool index = false)
    {
        var failure = SubscriptionEntry.ConnectionInterrupted;
        foreach (var endpoint in _addresses)
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_timeout);
            try
            {
                return await request(endpoint, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                _http.ReportPersonalFailure(ex);
            }
            catch (InvalidOperationException ex) when (index && ex.Message is "configuration-update-stale" or "configuration-update-invalid")
            {
                _http.ReportPersonalFailure(ex);
                failure = ex.Message;
            }
            catch (InvalidOperationException ex) when (index && ex.Message == "personal-http-404")
            {
                _http.ReportPersonalFailure(ex);
            }
            catch (InvalidOperationException ex) when (ex.Message is SubscriptionEntry.ConnectionInterrupted or "personal-http-503")
            {
                _http.ReportPersonalFailure(ex);
            }
        }

        throw new InvalidOperationException(failure);
    }
}
