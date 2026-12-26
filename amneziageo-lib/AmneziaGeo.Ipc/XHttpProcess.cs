using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Owns one HTTP or QUIC UDP carrier.
/// </summary>
public sealed class XHttpProcess : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    private readonly bool _modern;
    private string _failureCode = "";
    private readonly Process _process;
    private readonly IDisposable? _job;
    private readonly Action<string, Exception?>? _note;
    private readonly Action<XHttpPressure>? _pressure;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _stopGate = new();
    private readonly Task _output;
    private readonly Task _errors;
    private Task? _stop;
    private int _stopping;

    /// <summary>
    /// ctor
    /// </summary>
    private XHttpProcess(Process process, IDisposable? job, int port, Action<string, Exception?>? note, Action<XHttpPressure>? pressure, bool modern)
    {
        _modern = modern;
        _process = process;
        _job = job;
        _note = note;
        _pressure = pressure;
        LocalPort = port;
        ProcessId = process.Id;
        _output = DrainAsync(process.StandardOutput);
        _errors = DrainAsync(process.StandardError);
        Completion = ObserveAsync();
    }

    public string FailureCode => Volatile.Read(ref _failureCode);
    public int LocalPort { get; }
    public int ProcessId { get; }
    public Task<int> Completion { get; }
    public static string ExecutablePath => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "http-get-proxy.exe" : "http-get-proxy");

    /// <summary>
    /// Reports whether the owned child is running.
    /// </summary>
    public bool IsRunning
    {
        get
        {
            try
            {
                return !_process.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Starts a carrier for the selected UDP destination.
    /// </summary>
    public static Task<XHttpProcess> StartAsync(ResolvedTransportProxy selected, IPAddress dialAddress, CancellationToken ct,
        Action<string, Exception?>? note = null) => StartAsync(selected, dialAddress, ExecutablePath, ct, note, null);

    public static Task<XHttpProcess> StartAsync(ResolvedTransportProxy selected, IPAddress dialAddress, CancellationToken ct,
        Action<string, Exception?>? note, Action<XHttpPressure>? pressure) => StartAsync(selected, dialAddress, ExecutablePath, ct, note, pressure);

    internal static Task<XHttpProcess> StartAsync(ResolvedTransportProxy selected, IPAddress dialAddress, string executable,
        CancellationToken ct, Action<string, Exception?>? note = null) => StartAsync(selected, dialAddress, executable, ct, note, null);

    internal static Task<XHttpProcess> StartAsync(ResolvedTransportProxy selected, IPAddress dialAddress, string executable,
        CancellationToken ct, Action<string, Exception?>? note, Action<XHttpPressure>? pressure) =>
        StartCoreAsync(selected, dialAddress, executable, ct, note, pressure, false);

    public static Task<XHttpProcess> StartTransportAsync(ResolvedTransportProxy selected, IPAddress dialAddress, CancellationToken ct,
        Action<string, Exception?>? note = null, Action<XHttpPressure>? pressure = null) =>
        StartCoreAsync(selected, dialAddress, ExecutablePath, ct, note, pressure, true);

    internal static Task<XHttpProcess> StartTransportAsync(ResolvedTransportProxy selected, IPAddress dialAddress, string executable,
        CancellationToken ct, Action<string, Exception?>? note = null, Action<XHttpPressure>? pressure = null) =>
        StartCoreAsync(selected, dialAddress, executable, ct, note, pressure, true);

    private static async Task<XHttpProcess> StartCoreAsync(ResolvedTransportProxy selected, IPAddress dialAddress, string executable,
        CancellationToken ct, Action<string, Exception?>? note, Action<XHttpPressure>? pressure, bool modern)
    {
        ArgumentNullException.ThrowIfNull(selected);
        ArgumentNullException.ThrowIfNull(dialAddress);
        ct.ThrowIfCancellationRequested();
        using var reservation = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        reservation.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)reservation.LocalEndPoint!).Port;
        var profile = modern ? ProxyRuntimeProfile.Create(selected, port, dialAddress) : XHttpProfile.Create(selected, port, dialAddress);
        if (!File.Exists(executable))
        {
            throw new TransportProxyFault("xhttp-runtime-missing");
        }

        await CheckVersionAsync(executable, ct, modern).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        reservation.Dispose();
        var (process, job) = StartOwned(OwnedChildProcess.Command(executable));
        var carrier = new XHttpProcess(process, job, port, note, pressure, modern);
        try
        {
            await process.StandardInput.WriteAsync(profile.AsMemory(), ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            process.StandardInput.Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(modern ? TimeSpan.FromSeconds(60) : StartTimeout);
            try
            {
                var ready = await Task.WhenAny(carrier._ready.Task, carrier.Completion).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (ready != carrier._ready.Task || !carrier.IsRunning)
                {
                    if (!carrier.IsRunning)
                    {
                        await carrier.Completion.WaitAsync(deadline.Token).ConfigureAwait(false);
                    }

                    throw new TransportProxyFault(carrier.FailureCode.Length > 0 ? carrier.FailureCode : "xhttp-runtime-exited");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TransportProxyFault("xhttp-runtime-timeout");
            }

            ct.ThrowIfCancellationRequested();
            return carrier;
        }
        catch
        {
            await carrier.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task CheckVersionAsync(string executable, CancellationToken ct, bool modern = false)
    {
        var (process, job) = StartOwned(OwnedChildProcess.Command(executable, "version"));
        using (process)
        using (job)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            deadline.CancelAfter(StartTimeout);
            var output = VersionOutputAsync(process.StandardOutput);
            var errors = DiscardAsync(process.StandardError);
            try
            {
                await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                var version = await output.ConfigureAwait(false);
                await errors.ConfigureAwait(false);
                if (process.ExitCode != 0 || (modern ? version.Trim() != ProxyRuntimeProfile.RuntimeVersion : !version.StartsWith("HTTP GET 1 ", StringComparison.Ordinal)))
                {
                    throw new TransportProxyFault("xhttp-runtime-version");
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TransportProxyFault("xhttp-version-timeout");
            }
            finally
            {
                OwnedChildProcess.Kill(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
                await Task.WhenAll(output, errors).ConfigureAwait(false);
            }
        }
    }

    private static (Process Process, IDisposable? Job) StartOwned(ProcessStartInfo start)
    {
        return OwnedChildProcess.Start(start, static () => new TransportProxyFault("xhttp-runtime-start"));
    }

    private async Task DrainAsync(StreamReader reader)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (_modern ? line == "PROXY 2 ready" : line.Contains("HTTP GET 1 started", StringComparison.Ordinal))
            {
                _ready.TrySetResult();
            }

            if (ReadFailure(line) is { Length: > 0 } fault)
            {
                Volatile.Write(ref _failureCode, fault);
            }

            XHttpPressure.Forward(line, _pressure, _note, Volatile.Read(ref _stopping) != 0);
        }
    }

    internal static string ReadFailure(string line) => line.StartsWith("PROXY 2 failed ", StringComparison.Ordinal)
        && line[15..] is "bad-proxy" or "proxy-auth" or "proxy-tls" or "proxy-bad-answer" or "proxy-target-denied"
            or "proxy-datagram-limit" or "proxy-no-answer" or "proxy-rejected" ? line[15..] : "";

    public static async Task<TransportProxyProbeResult> ProbeQuicAsync(OfferedProxy proxy, IPAddress address, CancellationToken ct)
    {
        var profile = ProxyRuntimeProfile.Probe(proxy, address);
        if (!File.Exists(ExecutablePath))
        {
            return new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await CheckVersionAsync(ExecutablePath, deadline.Token, true).ConfigureAwait(false);
            var (process, job) = StartOwned(OwnedChildProcess.Command(ExecutablePath, "probe"));
            using (process)
            using (job)
            {
                var output = VersionOutputAsync(process.StandardOutput);
                var errors = VersionOutputAsync(process.StandardError);
                try
                {
                    await process.StandardInput.WriteAsync(profile.AsMemory(), deadline.Token).ConfigureAwait(false);
                    await process.StandardInput.FlushAsync(deadline.Token).ConfigureAwait(false);
                    process.StandardInput.Close();
                    await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                    var answer = await output.ConfigureAwait(false);
                    var messages = await errors.ConfigureAwait(false);
                    if (process.ExitCode == 0 && answer.Trim() == "PROXY 2 available")
                    {
                        return new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: 1);
                    }

                    var fault = messages.Split('\n').Select(line => ReadFailure(line.TrimEnd('\r'))).LastOrDefault(one => one.Length > 0);
                    return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, fault ?? "proxy-bad-answer");
                }
                finally
                {
                    OwnedChildProcess.Kill(process);
                    await process.WaitForExitAsync().ConfigureAwait(false);
                    await Task.WhenAll(output, errors).ConfigureAwait(false);
                }
            }
        }
        catch (TransportProxyFault ex) when (ex.Code == "xhttp-runtime-version")
        {
            return new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or Win32Exception or OperationCanceledException)
        {
            return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-no-answer");
        }
    }

    private static async Task<string> VersionOutputAsync(StreamReader reader)
    {
        var output = new StringBuilder();
        var buffer = new char[1024];
        while (true)
        {
            var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
            {
                return output.ToString();
            }

            if (output.Length < 8192)
            {
                output.Append(buffer, 0, Math.Min(read, 8192 - output.Length));
            }
        }
    }

    private static async Task DiscardAsync(StreamReader reader)
    {
        var buffer = new char[4096];
        while (await reader.ReadAsync(buffer).ConfigureAwait(false) > 0)
        {
        }
    }

    private async Task<int> ObserveAsync()
    {
        await _process.WaitForExitAsync().ConfigureAwait(false);
        var code = _process.ExitCode;
        await Task.WhenAll(_output, _errors).ConfigureAwait(false);
        if (Volatile.Read(ref _stopping) == 0)
        {
            _note?.Invoke($"The transport proxy carrier stopped with exit code {code}.", null);
        }

        return code;
    }

    /// <inheritdoc/>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        lock (_stopGate)
        {
            return new ValueTask(_stop ??= StopAsync());
        }
    }

    private async Task StopAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);
        _job?.Dispose();
        OwnedChildProcess.Kill(_process);
        try
        {
            await Completion.WaitAsync(StopTimeout).ConfigureAwait(false);
        }
        finally
        {
            _process.Dispose();
        }
    }

}
