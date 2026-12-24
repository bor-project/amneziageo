using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Remembers the addresses a tunneled app reached without ever looking up a name, and installs their routes before
/// it asks again. Such an address is knowable only by watching the app reach it, and that first attempt is the one
/// that fails - so the discovery is kept, restored on the next tunnel, and the moment any one of them shows up the
/// rest are routed with it. Keyed by the app rules themselves, so editing them starts a new memory.
/// </summary>
internal sealed class AppDestinationMemory
{
    // Enough for every data centre of every app a user routes; the oldest leave first.
    private const int MaxAddresses = 256;
    private const int SaveDelayMs = 5_000;
    private const int RetryDelayMs = 5_000;
    private const int RearmDelayMs = 30_000;
    private const long NoDeadline = long.MaxValue;

    private readonly IStateStore _store;
    private readonly DomainTracker _tracker;
    private readonly string _tunnelName;
    private readonly string _key;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _routeChanged = new(0, 1);
    private readonly SemaphoreSlim _saveChanged = new(0, 1);
    // Insertion order, oldest first, so the cap drops what has not been seen for longest.
    private readonly List<string> _known = [];
    private readonly HashSet<string> _index = new(StringComparer.Ordinal);
    private long _saveAt = NoDeadline;
    private bool _closed;

    /// <summary>
    /// ctor
    /// </summary>
    public AppDestinationMemory(
        IStateStore store,
        DomainTracker tracker,
        string tunnelName,
        IReadOnlyList<string> appRules,
        ILogger logger)
    {
        _store = store;
        _tracker = tracker;
        _tunnelName = tunnelName;
        _key = Key(appRules);
        _logger = logger;
    }

    /// <summary>
    /// Records addresses an app rule claimed and routes everything remembered along with them.
    /// </summary>
    public void Note(IReadOnlyList<string> ips)
    {
        lock (_lock)
        {
            if (_closed)
            {
                return;
            }

            var fresh = false;
            foreach (var ip in ips)
            {
                fresh |= Remember(ip);
            }

            if (fresh)
            {
                if (_saveAt == NoDeadline)
                {
                    _saveAt = Environment.TickCount64 + SaveDelayMs;
                    SignalChange(_saveChanged);
                }

                SignalChange(_routeChanged);
            }
        }
    }

    private bool Remember(string ip)
    {
        if (!Kept(ip) || !_index.Add(ip))
        {
            return false;
        }

        _known.Add(ip);
        if (_known.Count > MaxAddresses)
        {
            _index.Remove(_known[0]);
            _known.RemoveAt(0);
        }

        return true;
    }

    /// <summary>
    /// Records one address an app rule claimed.
    /// </summary>
    public void Note(IPAddress address)
    {
        Note([address.ToString()]);
    }

    /// <summary>
    /// Whether this address is one of the remembered destinations. Such an address keeps its route through an idle
    /// window: the app reaches it without a name, so the attempt that would earn the route back is the one that fails.
    /// </summary>
    public bool Holds(string ip)
    {
        lock (_lock)
        {
            return _index.Contains(ip);
        }
    }

    /// <summary>
    /// Restores the remembered addresses, routes them, and writes back what this session adds.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var listId = 0L;
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        try
        {
            listId = await ReadListIdAsync().ConfigureAwait(false);
            await LoadAsync(ct).ConfigureAwait(false);
            var routes = FollowRoutesAsync(ct);
            var writes = FollowWritesAsync(listId, ct);
            await Task.WhenAll(routes, writes).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "the remembered app address refresh ended");
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            var pending = default(string[]);
            lock (_lock)
            {
                _closed = true;
                if (_saveAt != NoDeadline)
                {
                    pending = _known.ToArray();
                }
            }

            if (pending is not null)
            {
                await PersistAsync(pending, listId, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private async Task<long> ReadListIdAsync()
    {
        try
        {
            return await _store.GetActiveRoutingListIdAsync(_tunnelName).ConfigureAwait(false) ?? 0;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "the routing list of {Tunnel} could not be read; remembered app addresses are stored untagged", _tunnelName);
            return 0;
        }
    }

    private async Task FollowRoutesAsync(CancellationToken ct)
    {
        var waitMs = 0;
        while (true)
        {
            await _routeChanged.WaitAsync(waitMs, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var ips = Array.Empty<string>();
            lock (_lock)
            {
                ips = _known.ToArray();
            }

            if (ips.Length == 0)
            {
                waitMs = Timeout.Infinite;
                continue;
            }

            waitMs = Arm(ips) ? RearmDelayMs : RetryDelayMs;
        }
    }

    private async Task FollowWritesAsync(long listId, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var save = default(string[]);
            var waitMs = Timeout.Infinite;
            lock (_lock)
            {
                var now = Environment.TickCount64;
                if (now >= _saveAt)
                {
                    save = _known.ToArray();
                    _saveAt = NoDeadline;
                }
                else if (_saveAt != NoDeadline)
                {
                    waitMs = (int)(_saveAt - now);
                }
            }

            if (save is null)
            {
                await _saveChanged.WaitAsync(waitMs, ct).ConfigureAwait(false);
                continue;
            }

            if (!await PersistAsync(save, listId, ct).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    var retryAt = Environment.TickCount64 + RetryDelayMs;
                    _saveAt = Math.Min(_saveAt, retryAt);
                }
            }
        }
    }

    private void OnAddressChanged(object? sender, EventArgs args)
    {
        lock (_lock)
        {
            if (!_closed && _known.Count > 0)
            {
                SignalChange(_routeChanged);
            }
        }
    }

    private static void SignalChange(SemaphoreSlim signal)
    {
        if (signal.CurrentCount == 0)
        {
            signal.Release();
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        try
        {
            var stored = await _store.GetDomainResolutionAsync(_tunnelName, _key, ct).ConfigureAwait(false);
            if (stored is null || stored.Ips.Count == 0)
            {
                return;
            }

            var taken = 0;
            lock (_lock)
            {
                var learned = _known.ToArray();
                _known.Clear();
                _index.Clear();
                foreach (var ip in stored.Ips)
                {
                    taken += Remember(ip) ? 1 : 0;
                }

                foreach (var ip in learned)
                {
                    Remember(ip);
                }
            }

            if (taken > 0)
            {
                _logger.LogInformation("{Count} address(es) your tunneled apps reached before are routed again from the start, so their first request does not have to fail to be recognised", taken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "the addresses remembered for tunneled apps could not be read");
        }
    }

    // An address worth remembering: IPv4, and one a packet goes to through a tunnel, so what an earlier version kept
    // of the machine itself or of a group is let go on the next start.
    private bool Kept(string ip)
    {
        return !ip.Contains(':')
            && IPAddress.TryParse(ip, out var address)
            && !SpecialAddresses.Holds(address)
            && !_tracker.IsLocal(address);
    }

    // Installs every remembered address; false while the adapter is not ready, so the caller keeps trying.
    private bool Arm(IReadOnlyList<string> ips)
    {
        try
        {
            return _tracker.UpdateAppIps(ips);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "the remembered app addresses could not be routed this round");
            return false;
        }
    }

    private async Task<bool> PersistAsync(IReadOnlyList<string> ips, long listId, CancellationToken ct)
    {
        try
        {
            var resolution = new DomainResolution(_key, ips);
            await _store.SaveDomainResolutionAsync(_tunnelName, resolution, listId, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "the addresses learned for tunneled apps could not be saved");
            return false;
        }
    }

    // A key no domain can collide with, tied to the app rules in force: change them and the old memory is ignored.
    private static string Key(IReadOnlyList<string> appRules)
    {
        var ordered = appRules.Select(rule => rule.Trim().ToLowerInvariant()).Where(rule => rule.Length > 0).ToList();
        ordered.Sort(StringComparer.Ordinal);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', ordered)));
        return "app:" + Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }
}
