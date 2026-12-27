using System.Diagnostics;
using System.Runtime.InteropServices;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Linux.App;

internal sealed class LinuxXrayProcess : IAsyncDisposable
{
    private static readonly string Executable = Path.Combine(AppContext.BaseDirectory, "xray");
    private readonly Process _process;
    private readonly Task _completion;
    private int _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    private LinuxXrayProcess(Process process)
    {
        _process = process;
        var output = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var exit = process.WaitForExitAsync();
        _completion = Task.WhenAll(exit, output, errors);
    }

    public static bool Available => File.Exists(Executable);

    public bool Running => Volatile.Read(ref _disposed) == 0 && !_completion.IsCompleted;

    public static async Task<LinuxXrayProcess> StartAsync(string config, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var directory = AppContext.BaseDirectory;
        var command = OwnedChildProcess.Command(Executable, "run", "-format", "json", "-c", "stdin:");
        command.Environment["XRAY_LOCATION_ASSET"] = directory;
        command.Environment.Remove("XRAY_TUN_FD");
        command.Environment.Remove("xray.tun.fd");

        var (process, _) = OwnedChildProcess.Start(command, static () =>
            new IOException("Could not start Xray"));
        var core = new LinuxXrayProcess(process);
        try
        {
            var json = config.AsMemory();
            await process.StandardInput.WriteAsync(json, ct).ConfigureAwait(false);
            process.StandardInput.Close();
            return core;
        }
        catch
        {
            await core.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        using (_process)
        {
            if (!_process.HasExited)
            {
                var pid = _process.Id;
                _ = Signal(pid, 15);
            }

            try
            {
                await _completion.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                OwnedChildProcess.Kill(_process);
                await _completion.ConfigureAwait(false);
            }
        }
    }

    [DllImport("libc", EntryPoint = "kill")]
    private static extern int Signal(int pid, int number);
}
