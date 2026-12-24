using System.Diagnostics;
using System.Net.NetworkInformation;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Local proxy of this machine: holds the listener to what the settings say and opens the firewall while it
/// runs. What the proxy opens leaves like any other socket here, so the routing table decides whether it rides
/// the tunnel.
/// </summary>
internal sealed class LocalProxyService : BackgroundService
{
    internal const string ChangeName = @"Global\AmneziaGeo.LocalProxy.Changed";
    private const string RuleName = "AmneziaGeo local proxy";
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);
    private static readonly LocalProxyOptions Disabled = new();

    private readonly SettingsStore _settings;
    private readonly AgentControl _control;
    private readonly ILogger<LocalProxyService> _logger;
    private readonly LocalProxyServer _server;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _wakeLock = new();
    private LocalProxyOptions _applied = Disabled;
    private volatile IReadOnlyList<string> _addresses = [];
    private int _addressesStale = 1;
    private bool _stopping;

    /// <summary>
    /// ctor
    /// </summary>
    public LocalProxyService(SettingsStore settings, AgentControl control, ILogger<LocalProxyService> logger)
    {
        _settings = settings;
        _control = control;
        _logger = logger;
        var outbound = new DirectProxyOutbound();
        _server = new LocalProxyServer(outbound, line => logger.LogInformation("{Line}", line));
    }

    internal static bool HandlesSetting(string key)
    {
        return key.StartsWith("proxy-", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the listener is up.
    /// </summary>
    public bool Running => _server.Running;

    /// <summary>
    /// Why the listener is down; empty while it holds.
    /// </summary>
    public string Error => _server.Error;

    /// <summary>
    /// Addresses other machines reach the proxy at; empty while it is not listening.
    /// </summary>
    public IReadOnlyList<string> Addresses => _server.Running ? _addresses : [];

    /// <summary>
    /// Clients holding a connection right now, one entry per connection.
    /// </summary>
    public IReadOnlyList<ProxyPeer> Peers()
    {
        return _server.Peers();
    }

    /// <summary>
    /// Asks the service to reconcile the listener.
    /// </summary>
    public void RequestRefresh()
    {
        lock (_wakeLock)
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
    }

    /// <summary>
    /// Applies saved settings before acknowledging the request.
    /// </summary>
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (await ApplyAsync(ct).ConfigureAwait(false))
        {
            RequestRefresh();
        }
    }

    private async Task<bool> ApplyAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stopping || (!_applied.Enabled && !await _settings.ProxyEnabledAsync(ct).ConfigureAwait(false)))
            {
                return false;
            }

            var current = await _settings.LoadAsync(ct).ConfigureAwait(false);
            var wanted = current.Proxy();
            var changed = wanted != _applied;
            var wasRunning = Running;
            var previousError = Error;

            if (changed || (wanted.Enabled && !wasRunning && wanted.IsValid()))
            {
                _server.Apply(wanted);
                _applied = wanted;
                if (changed || Running)
                {
                    var allowed = Running ? wanted : Disabled;
                    Firewall(allowed);
                }
            }

            var addressesChanged = RefreshAddresses();
            if (changed || addressesChanged || wasRunning != Running || previousError != Error)
            {
                _control.SignalStatus();
            }

            return wanted.Enabled && !Running && wanted.IsValid();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The local proxy could not apply its settings");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool RefreshAddresses()
    {
        if (!Running)
        {
            _addresses = [];
            Interlocked.Exchange(ref _addressesStale, 1);
            return false;
        }

        if (Interlocked.Exchange(ref _addressesStale, 0) == 0)
        {
            return false;
        }

        try
        {
            var addresses = LocalProxyServer.UsableAddresses();
            if (addresses.SequenceEqual(_addresses))
            {
                return false;
            }

            _addresses = addresses;
            return true;
        }
        catch (Exception ex)
        {
            Interlocked.Exchange(ref _addressesStale, 1);
            _logger.LogWarning(ex, "Could not read the addresses of the local proxy");
            return false;
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var listener = SettingChangeSignal.Listen(ChangeName, RequestRefresh, _logger);
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var retry = await ApplyAsync(stoppingToken).ConfigureAwait(false);
                var delay = retry ? RetryInterval : ReconcileInterval;
                await _wake.WaitAsync(delay, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                _stopping = true;
                _server.Stop();
                if (_applied.Enabled)
                {
                    Firewall(Disabled);
                }
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        base.Dispose();
        _server.Dispose();
    }

    private void OnAddressChanged(object? sender, EventArgs e)
    {
        Interlocked.Exchange(ref _addressesStale, 1);
        if (Running)
        {
            RequestRefresh();
        }
    }

    // The rule is rewritten whole on every change, so the ports it names are the ports in force.
    private void Firewall(LocalProxyOptions options)
    {
        Netsh($"advfirewall firewall delete rule name=\"{RuleName}\"");
        if (!options.Enabled)
        {
            return;
        }

        var ports = string.Join(',', options.Ports);
        if (Netsh($"advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=TCP localport={ports} profile=private,domain"))
        {
            _logger.LogInformation("firewall opened for the local proxy on {Ports}", ports);
        }
    }

    private bool Netsh(string arguments)
    {
        try
        {
            using var process = Process.Start(ChildOutput.OfSystem(new ProcessStartInfo("netsh", arguments)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }));
            if (process is null)
            {
                return false;
            }

            process.WaitForExit(10_000);
            return process.HasExited && process.ExitCode == 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "the firewall rule of the local proxy could not be written");
            return false;
        }
    }

}
