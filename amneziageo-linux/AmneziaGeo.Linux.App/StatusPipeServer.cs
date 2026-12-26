using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Serves the agent status/control pipe: pushes snapshots and executes the commands clients send.
/// </summary>
internal sealed class StatusPipeServer : IDisposable
{
    // .NET maps a named pipe to this unix socket on Linux.
    private static readonly string _socketPath = $"/tmp/CoreFxPipe_{IpcContract.PipeName}";

    private static readonly string _logChanged = SerializeLogChanged();

    private readonly LinuxAgent _agent;
    private readonly AgentLog _log;
    private readonly List<Client> _clients = [];
    private readonly Lock _gate = new();
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public StatusPipeServer(LinuxAgent agent, AgentLog log)
    {
        _agent = agent;
        _log = log;
    }

    /// <summary>
    /// Accepts clients until cancellation.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _agent.StateChanged += BroadcastAsync;
        _log.Store.Changed += OnLogChanged;
        var retry = new StatusPipeRetryDelay();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var stream = new NamedPipeServerStream(
                        IpcContract.PipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    try
                    {
                        OpenToDesktopSession();
                        await stream.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    retry.Reset();
                    _ = ServeAsync(stream, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var delay = retry.Next(initialSeconds: 1);
                    _log.Error("ipc", $"accept failed; retrying in {delay.TotalSeconds} s", ex);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
        finally
        {
            _log.Store.Changed -= OnLogChanged;
            _agent.StateChanged -= BroadcastAsync;
        }
    }

    // A root-run agent has to let the desktop session reach the socket it just created.
    private void OpenToDesktopSession()
    {
        if (Environment.GetEnvironmentVariable("USER") is "root" || Environment.UserName == "root")
        {
            try
            {
                if (File.Exists(_socketPath))
                {
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
                }
            }
            catch (Exception ex)
            {
                _log.Warn("ipc", $"could not relax {_socketPath} permissions: {ex.Message}");
            }
        }
    }

    private async Task ServeAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        var client = new Client(stream);
        lock (_gate)
        {
            _clients.Add(client);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var journal = client.SendLogChangesAsync(stop.Token);
        _log.Info("ipc", "client connected");
        try
        {
            await client.SendAsync(Serialize(await _agent.BuildSnapshotAsync(ct).ConfigureAwait(false)), ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                await HandleAsync(client, line, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log.Error("ipc", "client loop broke", ex);
        }
        finally
        {
            lock (_gate)
            {
                _clients.Remove(client);
            }

            stop.Cancel();
            await journal.ConfigureAwait(false);
            if (client.LinkWatch is { } watch)
            {
                await watch.DisposeAsync().ConfigureAwait(false);
            }

            client.Dispose();
            _log.Info("ipc", "client disconnected");
        }
    }

    private async Task HandleAsync(Client client, string line, CancellationToken ct)
    {
        var envelope = JsonSerializer.Deserialize<IpcEnvelope>(line, IpcJson.Options);
        if (envelope is not { Type: IpcContract.CommandType, Command: not null })
        {
            return;
        }

        var command = envelope.Command;
        var ack = command.Op switch
        {
            IpcContract.OpWatchLink => SetLinkWatch(client, command.Args, ct),
            IpcContract.OpWatchLog => SetLogWatch(client, command.Args),
            _ => await _agent.DispatchAsync(command, ct).ConfigureAwait(false),
        };
        var reply = JsonSerializer.Serialize(new IpcEnvelope(IpcContract.AckType, Ack: ack), IpcJson.Options);
        await client.SendAsync(reply, ct).ConfigureAwait(false);
    }

    private IpcAck SetLogWatch(Client client, IReadOnlyList<string> args)
    {
        if (args.Count > 1 || args.Count == 1 && !LinuxAgent.IsKnownLogTable(args[0]))
        {
            return new IpcAck(false, "invalid journal subscription");
        }

        lock (_gate)
        {
            client.LogTable = args.Count == 1 ? args[0] : null;
        }

        return new IpcAck(true, string.Empty);
    }

    private void OnLogChanged(string table)
    {
        lock (_gate)
        {
            foreach (var client in _clients)
            {
                if (client.LogTable == table)
                {
                    client.NotifyLogChanged(table);
                }
            }
        }
    }

    private IpcAck SetLinkWatch(
        Client client,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return new IpcAck(false, "invalid link watch");
        }

        var id = args[0];
        if (args.Count == 1)
        {
            client.LinkWatch?.Clear(id);
            return new IpcAck(true, string.Empty);
        }

        if (client.LinkWatch is null)
        {
            var logger = new AgentLogger<LinkPipeWatch>(_log, "ipc");
            client.LinkWatch = new LinkPipeWatch(
                client.SendAsync,
                name => _agent.LinkProbe(name) is not null,
                ex => logger.LogDebug(ex, "Link watcher disconnected"),
                ct);
        }

        var names = args.Skip(1).Distinct(StringComparer.Ordinal);
        client.LinkWatch.Replace(id, names, _agent.LinkProbe);
        return new IpcAck(true, string.Empty);
    }

    // Pushes a fresh snapshot to every connected client.
    private async Task BroadcastAsync(CancellationToken ct)
    {
        Client[] targets;
        lock (_gate)
        {
            if (_clients.Count == 0)
            {
                return;
            }

            targets = [.. _clients];
        }

        var line = Serialize(await _agent.BuildSnapshotAsync(ct).ConfigureAwait(false));
        foreach (var client in targets)
        {
            try
            {
                await client.SendAsync(line, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static string SerializeLogChanged()
    {
        var envelope = new IpcEnvelope(IpcContract.LogChangedType);
        return JsonSerializer.Serialize(envelope, IpcJson.Options);
    }

    private static string Serialize(StatusSnapshot snapshot) =>
        JsonSerializer.Serialize(new IpcEnvelope(IpcContract.SnapshotType, snapshot), IpcJson.Options);

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            foreach (var client in _clients)
            {
                client.Dispose();
            }

            _clients.Clear();
        }
    }

    /// <summary>
    /// One connected client with serialized line writes.
    /// </summary>
    private sealed class Client : IDisposable
    {
        private readonly NamedPipeServerStream _stream;
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private readonly Channel<string> _logChanges;
        private volatile string? _logTable;

        public LinkPipeWatch? LinkWatch { get; set; }

        public string? LogTable
        {
            get => _logTable;
            set => _logTable = value;
        }

        public void NotifyLogChanged(string table) => _logChanges.Writer.TryWrite(table);

        public async Task SendLogChangesAsync(CancellationToken ct)
        {
            try
            {
                var next = 0L;
                while (await _logChanges.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    var remaining = next - Environment.TickCount64;
                    if (remaining > 0)
                    {
                        var delay = TimeSpan.FromMilliseconds(remaining);
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }

                    if (_logChanges.Reader.TryRead(out var table) && table == LogTable)
                    {
                        await SendAsync(_logChanged, ct).ConfigureAwait(false);
                        next = Environment.TickCount64 + 1000;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        /// <summary>
        /// ctor
        /// </summary>
        public Client(NamedPipeServerStream stream)
        {
            _stream = stream;
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
            var queue = new BoundedChannelOptions(1)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest
            };
            _logChanges = Channel.CreateBounded<string>(queue);
        }

        /// <summary>
        /// Writes one line under the write lock.
        /// </summary>
        public async Task SendAsync(string line, CancellationToken ct)
        {
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _writer.Dispose();
            _writeLock.Dispose();
            _stream.Dispose();
        }
    }
}
