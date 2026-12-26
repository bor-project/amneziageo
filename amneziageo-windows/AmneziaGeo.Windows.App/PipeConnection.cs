using System.IO.Pipes;
using System.Text;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// A single connected status-pipe client, with serialized line writes.
/// </summary>
internal sealed class PipeConnection : IDisposable
{
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    /// <summary>
    /// ctor
    /// </summary>
    public PipeConnection(NamedPipeServerStream stream)
    {
        Stream = stream;
        _writer = new StreamWriter(stream, new UTF8Encoding(false), 1024, leaveOpen: true) { AutoFlush = true };
    }

    /// <summary>
    /// The underlying pipe stream.
    /// </summary>
    public NamedPipeServerStream Stream { get; }

    /// <summary>
    /// The connecting user's data scope.
    /// </summary>
    public BrokerScope? Scope { get; set; }

    internal bool TrayOnly { get; init; }

    internal LinkPipeWatch? LinkWatch { get; set; }
    internal string? LogTable { get; set; }

    private long _revision;
    private string? _lastSnapshot;

    internal bool UiAttached { get; set; }

    /// <summary>
    /// Writes a line to the client under the write lock.
    /// </summary>
    public Task SendAsync(string line, CancellationToken ct) => WriteAsync(line, 0, ct);

    internal Task SendSnapshotAsync(
        string line,
        long revision,
        CancellationToken ct) => WriteAsync(line, revision, ct);

    private async Task WriteAsync(
        string line,
        long revision,
        CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (revision > 0)
            {
                if (revision <= _revision)
                {
                    return;
                }

                _revision = revision;
                if (_lastSnapshot == line)
                {
                    return;
                }
            }

            var text = line.AsMemory();
            await _writer.WriteLineAsync(text, ct).ConfigureAwait(false);
            if (revision > 0)
            {
                _lastSnapshot = line;
            }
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
        Stream.Dispose();
    }
}
