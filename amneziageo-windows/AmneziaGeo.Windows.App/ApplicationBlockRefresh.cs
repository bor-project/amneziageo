using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class ApplicationBlockRefresh : IDisposable
{
    private static readonly TimeSpan _retryInterval = TimeSpan.FromSeconds(5);
    private readonly AppMatcher _matcher;
    private readonly Func<IReadOnlyList<ApplicationFilterTarget>, bool, bool> _apply;
    private readonly ILogger _logger;
    private readonly string _packageRoot;
    private readonly TimeSpan _reconciliationInterval;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _changed = new(0, 1);
    private FileSystemWatcher? _packages;
    private string[] _packageFolders = [];
    private string[] _profiles = [];
    private IReadOnlyList<ApplicationFilterTarget> _targets = [];
    private bool _rulesChanged = true;
    private int _packagesChanged;
    private int _watchFailed;
    private bool _retry;

    /// <summary>
    /// ctor
    /// </summary>
    internal ApplicationBlockRefresh(
        AppMatcher matcher,
        Func<IReadOnlyList<ApplicationFilterTarget>, bool, bool> apply,
        ILogger logger,
        string? packageRoot = null,
        TimeSpan? reconciliationInterval = null)
    {
        _matcher = matcher;
        _apply = apply;
        _logger = logger;
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        _packageRoot = packageRoot ?? Path.Combine(programFiles, "WindowsApps");
        _reconciliationInterval = reconciliationInterval ?? TimeSpan.FromSeconds(30);
    }

    internal void Install()
    {
        lock (_gate)
        {
            ApplyRules();
        }
    }

    internal bool Reload(IReadOnlyList<string> rules)
    {
        lock (_gate)
        {
            if (!_matcher.Reload(rules))
            {
                return false;
            }

            _rulesChanged = true;
            try
            {
                ApplyRules();
                return true;
            }
            finally
            {
                Wake();
            }
        }
    }

    internal async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var interval = WaitInterval();
                var signaled = await _changed.WaitAsync(interval, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                lock (_gate)
                {
                    var packagesChanged = Interlocked.Exchange(ref _packagesChanged, 0) != 0;
                    if (_matcher.HasMatchers && (!signaled || packagesChanged))
                    {
                        try
                        {
                            Refresh(verify: true);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "application block targets could not be refreshed");
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "application block refresh ended");
        }
    }

    private TimeSpan WaitInterval()
    {
        lock (_gate)
        {
            if (!_matcher.HasMatchers)
            {
                return Timeout.InfiniteTimeSpan;
            }

            return _retry || (_matcher.HasPackageRules && _packages is null)
                ? _retryInterval
                : _reconciliationInterval;
        }
    }

    private void ApplyRules()
    {
        if (!Refresh(verify: false))
        {
            throw new InvalidOperationException("Application blocking rules could not be applied");
        }
    }

    private bool Refresh(bool verify)
    {
        UpdatePackageWatcher();
        var folders = _matcher.PackageFolders(_packageRoot);
        var profiles = _matcher.FilterUserProfiles();
        if (_rulesChanged
            || !_packageFolders.SequenceEqual(folders, StringComparer.OrdinalIgnoreCase)
            || !_profiles.SequenceEqual(profiles, StringComparer.OrdinalIgnoreCase))
        {
            _targets = _matcher.FilterTargets(folders);
            _packageFolders = folders;
            _profiles = profiles;
            _rulesChanged = false;
        }

        _retry = !_apply(_targets, verify);
        return !_retry;
    }

    private void UpdatePackageWatcher()
    {
        var failed = Interlocked.Exchange(ref _watchFailed, 0) != 0;
        if (failed || !_matcher.HasPackageRules)
        {
            _packages?.Dispose();
            _packages = null;
        }

        if (_packages is not null || !_matcher.HasPackageRules)
        {
            return;
        }

        var watcher = default(FileSystemWatcher);
        try
        {
            watcher = new FileSystemWatcher(_packageRoot) { NotifyFilter = NotifyFilters.DirectoryName };
            watcher.Created += OnPackageChanged;
            watcher.Deleted += OnPackageChanged;
            watcher.Renamed += OnPackageRenamed;
            watcher.Error += OnWatchError;
            watcher.EnableRaisingEvents = true;
            _packages = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            watcher?.Dispose();
            _logger.LogDebug(ex, "package directory notifications could not be started");
        }
    }

    private void OnPackageChanged(object sender, FileSystemEventArgs e)
    {
        if (_matcher.MatchesPackageFolder(e.Name))
        {
            MarkPackageChange();
        }
    }

    private void OnPackageRenamed(object sender, RenamedEventArgs e)
    {
        if (_matcher.MatchesPackageFolder(e.OldName) || _matcher.MatchesPackageFolder(e.Name))
        {
            MarkPackageChange();
        }
    }

    private void OnWatchError(object sender, ErrorEventArgs e)
    {
        var error = e.GetException();
        _logger.LogDebug(error, "package directory notifications were interrupted");
        Interlocked.Exchange(ref _watchFailed, 1);
        MarkPackageChange();
    }

    private void MarkPackageChange()
    {
        Interlocked.Exchange(ref _packagesChanged, 1);
        Wake();
    }

    private void Wake()
    {
        lock (_changed)
        {
            if (_changed.CurrentCount == 0)
            {
                _changed.Release();
            }
        }
    }

    public void Dispose()
    {
        _packages?.Dispose();
    }
}