using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal static class ProtectionPipe
{
    private static readonly TimeSpan _retry = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _legacyRetry = TimeSpan.FromMilliseconds(3500);
    private static readonly TimeSpan _initialSnapshotTimeout = TimeSpan.FromSeconds(2);
    private const int ConnectTimeoutMs = 1500;

    private static string Name(string tunnel) => "ageo-protection-" + TunnelDevice.NameOf(tunnel);

    internal static async Task ServeAsync(
        string tunnel,
        WindowsProtection protection,
        ILogger logger,
        CancellationToken ct)
    {
        var path = Name(tunnel);
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(path, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, options);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var token = session.Token;
                var buffer = new byte[1];
                var closed = server.ReadAsync(buffer, token).AsTask();
                var sending = SendAsync(server, protection, token);
                await Task.WhenAny(closed, sending).ConfigureAwait(false);
                await session.CancelAsync().ConfigureAwait(false);
                try
                {
                    await Task.WhenAll(closed, sending).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "{Tunnel}: protection notification pipe failed", tunnel);
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                await Task.Delay(_retry, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task SendAsync(
        NamedPipeServerStream server,
        WindowsProtection protection,
        CancellationToken ct)
    {
        var previous = default(ProtectionSignal);
        while (!ct.IsCancellationRequested)
        {
            var (signal, changed) = protection.Snapshot();
            if (previous != signal)
            {
                var line = JsonSerializer.Serialize(signal) + "\n";
                var bytes = Encoding.UTF8.GetBytes(line);
                await server.WriteAsync(bytes, ct).ConfigureAwait(false);
                previous = signal;
            }

            await changed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    internal static async Task WatchAsync(
        string tunnel,
        Func<ProtectionSignal, CancellationToken, Task> receive,
        ILogger logger,
        CancellationToken ct)
    {
        var path = Name(tunnel);
        var options = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        var legacy = default(ProtectionSignal);
        var supportsNotifications = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", path, PipeDirection.InOut, options, TokenImpersonationLevel.Identification);
                await client.ConnectAsync(ConnectTimeoutMs, ct).ConfigureAwait(false);
                supportsNotifications = true;
                await ReceiveAsync(client, receive, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException or JsonException)
            {
                logger.LogDebug(ex, "{Tunnel}: protection notification stream disconnected", tunnel);
            }

            if (!supportsNotifications)
            {
                var signal = await RuntimeSnapshotPipe.ReadProtectionAsync(tunnel, logger, ct).ConfigureAwait(false);
                if (signal is not null && signal != legacy)
                {
                    await receive(signal, ct).ConfigureAwait(false);
                    legacy = signal;
                }
            }

            var delay = supportsNotifications ? _retry : _legacyRetry;
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static async Task ReceiveAsync(
        NamedPipeClientStream client,
        Func<ProtectionSignal, CancellationToken, Task> receive,
        CancellationToken ct)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = session.Token;
        var options = new BoundedChannelOptions(1)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest
        };
        var pending = Channel.CreateBounded<ProtectionSignal>(options);
        var reading = ReadAsync(client, pending.Writer, session);
        try
        {
            await foreach (var signal in pending.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                await receive(signal, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            await reading.ConfigureAwait(false);
        }
    }

    private static async Task ReadAsync(
        NamedPipeClientStream client,
        ChannelWriter<ProtectionSignal> pending,
        CancellationTokenSource session)
    {
        var token = session.Token;
        try
        {
            using var reader = new StreamReader(client, Encoding.UTF8, leaveOpen: true);
            using var first = CancellationTokenSource.CreateLinkedTokenSource(token);
            first.CancelAfter(_initialSnapshotTimeout);
            var line = await reader.ReadLineAsync(first.Token).ConfigureAwait(false);
            first.CancelAfter(Timeout.InfiniteTimeSpan);
            while (line is not null)
            {
                var signal = JsonSerializer.Deserialize<ProtectionSignal>(line);
                if (signal is null)
                {
                    return;
                }

                pending.TryWrite(signal);
                line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            pending.TryComplete();
        }
    }
}
