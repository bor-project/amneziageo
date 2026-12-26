using System.Diagnostics;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly IDisposable? _job;
    private readonly Task _drainOutput;
    private readonly Task _drainErrors;

    /// <summary>
    /// ctor
    /// </summary>
    private XrayProcess(Process process, IDisposable? job)
    {
        _process = process;
        _job = job;
        _drainOutput = _process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        _drainErrors = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        Exited = _process.WaitForExitAsync();
    }

    public static string Executable => Path.Combine(AppContext.BaseDirectory, "xray.exe");
    public static bool Available => File.Exists(Executable);
    public Task Exited { get; }
    public int ExitCode => _process.ExitCode;

    public static async Task ValidateAsync(string config, ILogger logger, CancellationToken ct)
    {
        await using var core = await StartAsync(config, logger, ct, validate: true).ConfigureAwait(false);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await core.Exited.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Xray configuration validation timed out");
            throw new ConnectFailureException(ConnectFailureReason.EngineStartFailed, "Xray did not finish checking the configuration.");
        }

        if (core.ExitCode != 0)
        {
            throw new ConnectFailureException(ConnectFailureReason.ConfigInvalid, $"Xray rejected the configuration (exit {core.ExitCode}).");
        }
    }

    public static async Task<XrayProcess> StartAsync(
        string config,
        ILogger logger,
        CancellationToken ct,
        bool validate = false)
    {
        var executable = Executable;
        if (!File.Exists(executable))
        {
            throw new ConnectFailureException(ConnectFailureReason.EngineUnavailable, "Xray core is missing from this installation.");
        }

        var arguments = validate ? new[] { "run", "-test", "-format", "json", "-c", "stdin:" }
            : ["run", "-format", "json", "-c", "stdin:"];
        var start = OwnedChildProcess.Command(executable, arguments);
        var assetPath = AppContext.BaseDirectory;
        start.Environment["XRAY_LOCATION_ASSET"] = assetPath;
        start.Environment.Remove("XRAY_TUN_FD");
        var (process, job) = OwnedChildProcess.Start(start, static () =>
            new ConnectFailureException(ConnectFailureReason.EngineStartFailed, "Windows could not start Xray."));
        var core = new XrayProcess(process, job);
        try
        {
            var input = config.AsMemory();
            await process.StandardInput.WriteAsync(input, ct).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
            process.StandardInput.Close();
            return core;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Unable to provide the configuration to Xray");
            await core.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using (_process)
        {
            _job?.Dispose();
            await Exited.ConfigureAwait(false);
            await Task.WhenAll(_drainOutput, _drainErrors).ConfigureAwait(false);
        }
    }
}
