using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Routes shared traffic and substituted addresses through a local adapter on demand.
/// </summary>
internal sealed class HotspotGateway
{
    private const string AdapterName = "AmneziaGeo Gateway";
    // Address the adapter answers on.
    private const string AdapterHost = "172.31.72.1";
    private const string AdapterAddress = AdapterHost + "/24";
    // Hop the adapter answers for, and the one its routes go through.
    private const string AdapterHop = "172.31.72.2";
    // Metric of the default route on the gateway. Every other way out of this machine is a better one, so nothing
    // of its own goes here; sharing has none of the others to choose from and takes this one.
    private const uint CarriedMetric = 9000;
    // Address sharing hands its clients by default; it is settable, so the machine is asked instead of assumed.
    private const string DefaultScope = "192.168.137.1";
    private const string ScopeKey = @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters";
    private const string GatewayExe = "gateway.exe";
    private const int StopWaitMs = 5000;
    private const int PollMs = 5_000;
    private const int IdlePollMs = 60_000;
    private const int AdapterPollMs = 100;
    private readonly GatewayDemand _demand = new();
    private long _sampleAt;
    private long _retryAt;
    private long _readyBy;

    private readonly string _tunnel;
    private readonly DnsProxy _proxy;
    private readonly RouteManager _routes;
    private readonly WindowsFirewall _firewall;
    private readonly IProxyOutbound _outbound;
    private readonly int _mtu;
    private readonly Action<IPAddress> _note;
    private readonly ILogger<HotspotGateway> _logger;
    private readonly SubstitutedAddresses? _substituted;
    private readonly GatewayPressure _pressure;
    private readonly IStateStore _store;
    private volatile GatewayTimeline? _timeline;
    private Task _pending = Task.CompletedTask;
    private readonly GatewayLoopGuard? _guard;
    private readonly HotspotNames _names = new();
    private HotspotProxy? _relay;
    private Process? _process;
    private IPAddress? _served;
    private uint? _carried;
    private bool _reported;
    private int _servingMisses;
    // Addresses the system got in place of real ones that are routed into the gateway, and the adapter they are on.
    private readonly HashSet<IPAddress> _taken = [];
    private readonly Dictionary<IPAddress, (ulong Out, ulong In)> _permits = [];
    private int _permitGeneration;
    private uint? _takenIndex;

    /// <summary>
    /// ctor
    /// </summary>
    public HotspotGateway(
        string tunnel,
        DnsProxy proxy,
        RouteManager routes,
        WindowsFirewall firewall,
        IProxyOutbound outbound,
        int mtu,
        Action<IPAddress> note,
        ILogger<HotspotGateway> logger,
        IStateStore store,
        SubstitutedAddresses? substituted = null,
        Action<ProtectionIssue, int>? report = null,
        GatewayLoopGuard? guard = null)
    {
        _tunnel = tunnel;
        _proxy = proxy;
        _routes = routes;
        _firewall = firewall;
        _outbound = outbound;
        _mtu = mtu;
        _note = note;
        _logger = logger;
        _store = store;
        _substituted = substituted;
        _pressure = new GatewayPressure(logger, report);
        _guard = guard;
    }

    internal GatewaySnapshot? Snapshot() => _timeline?.Snapshot();

    internal void PrepareSharing() => _demand.Prepare(Environment.TickCount64);

    internal static GatewayLoopGuard CreateGuard(ILogger logger)
    {
        var adapter = IPAddress.Parse(AdapterHost);
        var hop = IPAddress.Parse(AdapterHop);
        return new GatewayLoopGuard(adapter, hop, logger);
    }

    /// <summary>
    /// Follows the access point up and down until the session ends.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        if (_substituted is not null)
        {
            _substituted.Added += OnSubstituted;
        }

        var listening = WatchAddresses();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var next = Move();
                var delay = listening ? next : Math.Min(next, PollMs);
                await _demand.WaitAsync(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            if (listening)
            {
                NetworkChange.NetworkAddressChanged -= OnAddressChanged;
            }

            if (_substituted is not null)
            {
                _substituted.Added -= OnSubstituted;
            }

            Lower();
            _pressure.Stopped();
            await _pending.ConfigureAwait(false);
        }
    }

    private bool WatchAddresses()
    {
        try
        {
            NetworkChange.NetworkAddressChanged += OnAddressChanged;
            return true;
        }
        catch (NetworkInformationException ex)
        {
            _logger.LogDebug(ex, "Could not subscribe to address changes");
            return false;
        }
    }

    private void OnAddressChanged(object? sender, EventArgs args) => _demand.Wake();

    private void OnSubstituted(IPAddress address) => _demand.Wake();

    private int Move()
    {
        try
        {
            var point = Point();
            var now = Environment.TickCount64;
            var sharing = point is not null;
            var substitution = _substituted?.Any == true;
            var use = _demand.Current(now, sharing, substitution);
            if (use == GatewayUse.None)
            {
                if (_process is not null)
                {
                    Lower();
                }

                _pressure.Stopped();
                _retryAt = 0;
                return IdlePollMs;
            }

            var process = _process;
            if (process is not null && process.HasExited)
            {
                Sample(process, stopped: true);
                Lower();
            }

            if (_process is null)
            {
                if (now < _retryAt)
                {
                    return (int)(_retryAt - now);
                }

                _retryAt = now + PollMs;
                Raise();
                if (_process is null)
                {
                    return PollMs;
                }

                _readyBy = now + 3_000;
                _sampleAt = now + PollMs;
            }

            var tick = now >= _sampleAt;
            if (tick)
            {
                Sample(_process, stopped: false);
                _sampleAt = now + PollMs;
            }

            var index = _routes.FindInterfaceIndex(AdapterName);
            var active = index ?? 0u;
            _guard?.SetInterface(active);
            _firewall.PermitGateway(index);
            if (index is null)
            {
                return now < _readyBy ? AdapterPollMs : PollMs;
            }

            if (_takenIndex is not null && _takenIndex != index)
            {
                Release();
            }

            if (_carried is not null && _carried != index)
            {
                Uncarry();
            }

            if (use == GatewayUse.Sharing)
            {
                Carry(index.Value);
            }
            else
            {
                Uncarry();
            }

            if (substitution)
            {
                Take(index.Value);
            }

            Serve(point, tick);
            var remaining = _sampleAt - Environment.TickCount64;
            return (int)Math.Max(1L, remaining);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not update the gateway");
            return PollMs;
        }
    }

    private void Serve(IPAddress? point, bool tick)
    {
        if (point is null)
        {
            if (_served is not null)
            {
                _proxy.StopServingClients();
                _served = null;
                _names.Clear();
            }

            return;
        }

        if (_served is null || !_served.Equals(point))
        {
            _proxy.StopServingClients();
            _served = _proxy.ServeClients(point, _names) ? point : null;
            _servingMisses = 0;
        }

        if (_served is not null && tick)
        {
            if (_proxy.AnswersClients())
            {
                _servingMisses = 0;
            }
            else if (++_servingMisses >= 3)
            {
                _logger.LogWarning("Restarting the unresponsive access point DNS listener");
                _proxy.StopServingClients();
                _served = null;
                _servingMisses = 0;
            }
        }
    }

    private void Sample(Process process, bool stopped)
    {
        try
        {
            if (stopped)
            {
                _pressure.Exited(process.ExitCode, Environment.TickCount64);
                return;
            }

            var processorMs = process.TotalProcessorTime.TotalMilliseconds;
            var flows = _relay?.UdpFlows ?? 0;
            var denied = _relay?.TakeSendDenial() ?? false;
            var loop = _guard?.HasRecurringReturns() == true;
            var now = Environment.TickCount64;
            _pressure.Sample(now, processorMs, flows, denied, loop);
            Observe(now, processorMs);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _logger.LogDebug(ex, "the gateway process sample was unavailable");
            Observe(Environment.TickCount64, null);
        }
    }

    private void Observe(
        long now,
        double? cpuMs,
        bool ending = false)
    {
        var timeline = _timeline;
        if (timeline is null)
        {
            return;
        }

        if (ending)
        {
            _timeline = null;
        }

        var alert = timeline.Observe(now, cpuMs, _pressure.Issue);
        if (alert != GatewayAlert.None)
        {
            var snapshot = timeline.Snapshot();
            var service = TunnelPaths.AgentServiceName();
            var agent = (int)ProcessCatalog.PidOf(service);
            _pending = GatewayDiagnostics.RememberAsync(snapshot, alert, agent, _store, _logger, _pending);
        }
    }

    private void Raise()
    {
        var exe = Path.Combine(AppContext.BaseDirectory, GatewayExe);
        if (!File.Exists(exe))
        {
            _pressure.Missing();
            if (!_reported)
            {
                _reported = true;
                _logger.LogWarning("what the clients of the access point open keeps leaving past the rules of this machine: {Exe} is not installed", exe);
            }

            return;
        }

        var relay = new HotspotProxy(_names, _outbound, _logger, _note, _substituted, _guard);
        if (!relay.Start())
        {
            relay.Dispose();
            return;
        }

        _relay = relay;
        _process = Launch(exe, relay);
        if (_process is null)
        {
            Lower();
            return;
        }

        _pressure.Started(Environment.TickCount64);
        _logger.LogInformation("Gateway started with local relay on port {Port}", relay.Port);
    }

    // Gives sharing a way out for everything, not just the addresses this machine hands its clients: a client that
    // dials an address it was never told - no name looked up, nothing to stand in for - reaches the gateway too and
    // goes out under the same rules. Held only while this machine has a way out of its own to prefer, so what goes
    // out of the gateway is never sent back into it.
    private void Carry(uint index)
    {
        if (!Uplinked())
        {
            Uncarry();
            return;
        }

        if (_carried is not null)
        {
            return;
        }

        if (!IPAddress.TryParse(AdapterHop, out var hop))
        {
            return;
        }

        if (_routes.AddCarriedDefault(index, hop, CarriedMetric))
        {
            _carried = index;
        }
    }

    private void Take(uint index)
    {
        if (_substituted is null || !IPAddress.TryParse(AdapterHop, out var hop))
        {
            return;
        }

        _takenIndex = index;
        foreach (var address in _substituted.All)
        {
            if (!_taken.Contains(address))
            {
                if (!_routes.AddGatewayHost(_tunnel, address, index, hop))
                {
                    continue;
                }

                _taken.Add(address);
            }

            if (!_firewall.Enabled || (_permitGeneration == _firewall.Generation && _permits.ContainsKey(address)))
            {
                continue;
            }

            var octets = address.GetAddressBytes();
            var numeric = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(octets);
            if (_firewall.TryPermitHost(numeric, out var outgoing, out var incoming, out var generation))
            {
                if (generation != _permitGeneration)
                {
                    _permits.Clear();
                    _permitGeneration = generation;
                }

                _permits[address] = (outgoing, incoming);
            }
        }
    }

    private void Release()
    {
        if (_permits.Count > 0)
        {
            var filters = _permits.Values.ToArray();
            _firewall.DeleteHostFilters(filters, _permitGeneration);
            _permits.Clear();
        }

        if (_takenIndex is { } index)
        {
            foreach (var address in _taken)
            {
                _routes.RemoveGatewayHost(_tunnel, address, index);
            }
        }

        _taken.Clear();
        _takenIndex = null;
    }

    private void Uncarry()
    {
        if (_carried is not { } carried)
        {
            return;
        }

        _carried = null;
        _routes.RemoveCarriedDefault(carried);
    }

    // Whether another adapter of this machine still holds a way out.
    private static bool Uplinked()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.Name == AdapterName)
            {
                continue;
            }

            foreach (var hop in nic.GetIPProperties().GatewayAddresses)
            {
                if (hop.Address.AddressFamily == AddressFamily.InterNetwork && !hop.Address.Equals(IPAddress.Any))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void Lower()
    {
        Observe(Environment.TickCount64, null, ending: true);
        _firewall.PermitGateway(null);
        _proxy.StopServingClients();
        Uncarry();
        Release();
        var process = _process;
        _process = null;
        if (process is not null)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(StopWaitMs);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "the gateway of the access point did not come down cleanly");
            }

            process.Dispose();
        }

        _relay?.Dispose();
        _relay = null;
        _guard?.Reset();
        _names.Clear();
        if (_served is not null)
        {
            _served = null;
            _logger.LogInformation("the clients of the access point are no longer carried by this machine");
        }
    }

    private Process? Launch(string exe, HotspotProxy relay)
    {
        try
        {
            var info = new ProcessStartInfo(exe)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            if (_guard is not null)
            {
                info.Environment["AMNEZIAGEO_HOTSPOT_GUARD"] = "1";
            }

            info.ArgumentList.Add("--name");
            info.ArgumentList.Add(AdapterName);
            info.ArgumentList.Add("--address");
            info.ArgumentList.Add(AdapterAddress);
            info.ArgumentList.Add("--routes");
            info.ArgumentList.Add(HotspotNames.Prefix);
            info.ArgumentList.Add("--proxy");
            var port = relay.Port.ToString(CultureInfo.InvariantCulture);
            var endpoint = "127.0.0.1:" + port;
            info.ArgumentList.Add(endpoint);
            info.ArgumentList.Add("--mtu");
            info.ArgumentList.Add(_mtu.ToString(CultureInfo.InvariantCulture));
            info.ArgumentList.Add("--parent");
            info.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));

            var process = Process.Start(ChildOutput.Ours(info));
            if (process is null)
            {
                return null;
            }

            var timeline = new GatewayTimeline(process.Id, relay.Traffic, Environment.TickCount64);
            _timeline = timeline;
            process.OutputDataReceived += (_, line) =>
            {
                if (line.Data is { } data && data.StartsWith(GatewayTimeline.Prefix, StringComparison.Ordinal))
                {
                    timeline.ChildCounters(data);
                    return;
                }

                Note(line.Data, warn: false);
            };
            process.ErrorDataReceived += (_, line) => Note(line.Data, warn: true);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex)
        {
            _pressure.Failed(ex);
            _logger.LogWarning(ex, "the gateway of the access point did not start; what its clients open keeps leaving past the rules of this machine");
            return null;
        }
    }

    private void Note(string? line, bool warn)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        if (warn || line.StartsWith("warn gateway udp growth limited ", StringComparison.Ordinal))
        {
            _logger.LogWarning("gateway: {Line}", line);
            return;
        }

        _logger.LogDebug("gateway: {Line}", line);
    }

    // The address sharing answers its clients on, while an adapter of this machine carries it.
    private static IPAddress? Point()
    {
        if (!IPAddress.TryParse(Scope(), out var scope))
        {
            return null;
        }

        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            foreach (var address in nic.GetIPProperties().UnicastAddresses)
            {
                if (address.Address.Equals(scope))
                {
                    return scope;
                }
            }
        }

        return null;
    }

    internal static string Scope()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ScopeKey);
            return key?.GetValue("ScopeAddress") as string ?? DefaultScope;
        }
        catch (Exception)
        {
            return DefaultScope;
        }
    }

    /// <summary>
    /// Range the sharing keeps the clients of the access point in; null while the scope is not a plain IPv4 address.
    /// </summary>
    internal static string? ScopeRange()
    {
        if (!IPAddress.TryParse(Scope(), out var scope))
        {
            return null;
        }

        var octets = scope.GetAddressBytes();
        return octets.Length == 4 ? $"{octets[0]}.{octets[1]}.{octets[2]}.0/24" : null;
    }
}
