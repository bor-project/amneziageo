using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace AmneziaGeo.Routing;

/// <summary>
/// Reads the far ends of the sockets a Linux machine holds off the lines of its socket tables.
/// </summary>
public static class SocketTables
{
    private const int LocalColumn = 1;
    private const int RemoteColumn = 2;
    private const int StateColumn = 3;
    private const int V4HexLength = 8;
    private const int V6HexLength = 32;
    private const string Listening = "0A";
    private const string Mapped = "0000000000000000FFFF0000";

    /// <summary>
    /// A socket row with its local port, IPv4 peer and listening state.
    /// </summary>
    public readonly record struct Row(int? Port, uint? Peer, bool Listening);

    /// <summary>
    /// Reads the rows that can contribute to the set of listeners or live peers.
    /// </summary>
    public static List<Row> Read(Stream stream)
    {
        var rows = new List<Row>();
        const int bufferSize = 8192;
        var pool = ArrayPool<char>.Shared;
        var buffer = pool.Rent(bufferSize);
        var bytePool = ArrayPool<byte>.Shared;
        var bytes = bytePool.Rent(bufferSize);
        var pending = 0;
        try
        {
            while (true)
            {
                var capacity = Math.Min(bytes.Length, buffer.Length - pending);
                var input = bytes.AsSpan(0, capacity);
                var count = stream.Read(input);
                if (count == 0)
                {
                    Add(buffer.AsSpan(0, pending));
                    return rows;
                }

                var decoded = input[..count];
                var destination = buffer.AsSpan(pending);
                Encoding.ASCII.GetChars(decoded, destination);
                var text = buffer.AsSpan(0, pending + count);
                var newline = text.IndexOf('\n');
                while (newline >= 0)
                {
                    Add(text[..newline]);
                    text = text[(newline + 1)..];
                    newline = text.IndexOf('\n');
                }

                pending = text.Length;
                if (pending == buffer.Length)
                {
                    var larger = pool.Rent(buffer.Length * 2);
                    text.CopyTo(larger);
                    pool.Return(buffer);
                    buffer = larger;
                }
                else
                {
                    text.CopyTo(buffer);
                }
            }
        }
        finally
        {
            pool.Return(buffer);
            bytePool.Return(bytes);
        }

        void Add(ReadOnlySpan<char> line)
        {
            var row = Parse(line);
            if (row.Peer.HasValue || row.Listening && row.Port.HasValue)
            {
                rows.Add(row);
            }
        }
    }

    /// <summary>
    /// The local ports of a table of stream sockets this machine takes connections in on.
    /// </summary>
    public static HashSet<int> Listeners(IEnumerable<string> lines)
    {
        var rows = lines.Select(line => Parse(line.AsSpan()));
        return ListeningPorts(rows);
    }

    /// <summary>
    /// Collects local ports of listening sockets.
    /// </summary>
    public static HashSet<int> ListeningPorts(IEnumerable<Row> rows)
    {
        var ports = new HashSet<int>();
        foreach (var row in rows)
        {
            if (row.Listening && row.Port is { } port)
            {
                ports.Add(port);
            }
        }

        return ports;
    }

    /// <summary>
    /// Adds the far end of every socket of a table, host order; a socket on one of the accepting ports is a
    /// connection this machine took in and is left out.
    /// </summary>
    public static void Peers(IEnumerable<string> lines, IReadOnlySet<int>? accepting, HashSet<uint> peers)
    {
        var rows = lines.Select(line => Parse(line.AsSpan()));
        AddPeers(rows, accepting, peers);
    }

    /// <summary>
    /// Adds peer addresses except those on one of the accepting ports.
    /// </summary>
    public static void AddPeers(IEnumerable<Row> rows, IReadOnlySet<int>? accepting, HashSet<uint> peers)
    {
        foreach (var row in rows)
        {
            if (row.Peer is { } peer && (row.Port is not { } port || accepting?.Contains(port) != true))
            {
                peers.Add(peer);
            }
        }
    }

    private static Row Parse(ReadOnlySpan<char> line)
    {
        Span<Range> columns = stackalloc Range[StateColumn + 2];
        var count = line.Split(columns, ' ', StringSplitOptions.RemoveEmptyEntries);
        if (count <= RemoteColumn)
        {
            return default;
        }

        var remote = line[columns[RemoteColumn]];
        var colon = remote.IndexOf(':');
        var peer = colon > 0 ? Address(remote[..colon]) : null;
        var listening = count > StateColumn
            && line[columns[StateColumn]].TrimEnd('\r').Equals(Listening, StringComparison.OrdinalIgnoreCase);
        var port = peer.HasValue || listening ? Port(line[columns[LocalColumn]]) : null;
        return new Row(port, peer, listening);
    }

    // Each address is printed as host-order words, and an IPv4 socket on a dual-stack listener shows up mapped.
    private static uint? Address(ReadOnlySpan<char> hex)
    {
        if (hex.Length == V6HexLength)
        {
            return hex.StartsWith(Mapped, StringComparison.OrdinalIgnoreCase) ? Address(hex[Mapped.Length..]) : null;
        }

        if (hex.Length != V4HexLength || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var word) || word == 0)
        {
            return null;
        }

        return BinaryPrimitives.ReverseEndianness(word);
    }

    // The port an endpoint of a table names after its address.
    private static int? Port(ReadOnlySpan<char> endpoint)
    {
        var colon = endpoint.LastIndexOf(':');

        return colon > 0 && int.TryParse(endpoint[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port)
            ? port
            : null;
    }
}
