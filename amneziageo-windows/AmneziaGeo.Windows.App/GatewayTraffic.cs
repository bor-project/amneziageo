using System.Net.Sockets;

namespace AmneziaGeo.Windows.App;

internal sealed record GatewayTrafficSnapshot
{
    public int Current { get; init; }
    public int Peak { get; init; }
    public long Created { get; init; }
    public long Released { get; init; }
    public long SentPackets { get; init; }
    public long SentBytes { get; init; }
    public long ReceivedPackets { get; init; }
    public long ReceivedBytes { get; init; }
    public long RepeatSends { get; init; }
    public long OwnAddress { get; init; }
    public long Malformed { get; init; }
    public long Substituted { get; init; }
    public long Unassigned { get; init; }
    public long Returns { get; init; }
    public long Blocked { get; init; }
    public long OpenFailures { get; init; }
    public long SocketLimits { get; init; }
    public long ResolveFailures { get; init; }
    public long SendFailures { get; init; }
    public long AccessDenied { get; init; }
    public long ReadFailures { get; init; }
    public long ReplyFailures { get; init; }
    public long RelayFailures { get; init; }
}

internal sealed class GatewayTraffic
{
    private readonly Lock _flows = new();
    private int _current;
    private int _peak;
    private long _created;
    private long _released;
    private long _sentPackets;
    private long _sentBytes;
    private long _receivedPackets;
    private long _receivedBytes;
    private long _repeatSends;
    private long _ownAddress;
    private long _malformed;
    private long _substituted;
    private long _unassigned;
    private long _returns;
    private long _blocked;
    private long _openFailures;
    private long _socketLimits;
    private long _resolveFailures;
    private long _sendFailures;
    private long _accessDenied;
    private long _readFailures;
    private long _replyFailures;
    private long _relayFailures;

    internal int Current => Volatile.Read(ref _current);

    internal void Opened()
    {
        lock (_flows)
        {
            _created++;
            _current++;
            _peak = Math.Max(_peak, _current);
        }
    }

    internal void Released()
    {
        lock (_flows)
        {
            _released++;
            _current--;
        }
    }

    internal void Sent(int bytes, bool repeat)
    {
        Interlocked.Increment(ref _sentPackets);
        Interlocked.Add(ref _sentBytes, bytes);
        if (repeat)
        {
            Interlocked.Increment(ref _repeatSends);
        }
    }

    internal void Received(int bytes)
    {
        Interlocked.Increment(ref _receivedPackets);
        Interlocked.Add(ref _receivedBytes, bytes);
    }

    internal void OpenFailed(SocketError error)
    {
        Interlocked.Increment(ref _openFailures);
        if (error is SocketError.NoBufferSpaceAvailable or SocketError.TooManyOpenSockets or SocketError.AddressAlreadyInUse)
        {
            Interlocked.Increment(ref _socketLimits);
        }
    }

    internal void SendFailed(bool denied)
    {
        Interlocked.Increment(ref _sendFailures);
        if (denied)
        {
            Interlocked.Increment(ref _accessDenied);
        }
    }

    internal void OwnAddress() => Interlocked.Increment(ref _ownAddress);
    internal void Malformed() => Interlocked.Increment(ref _malformed);
    internal void Substituted() => Interlocked.Increment(ref _substituted);
    internal void Unassigned() => Interlocked.Increment(ref _unassigned);
    internal void Returned() => Interlocked.Increment(ref _returns);
    internal void Blocked() => Interlocked.Increment(ref _blocked);
    internal void ResolveFailed() => Interlocked.Increment(ref _resolveFailures);
    internal void ReadFailed() => Interlocked.Increment(ref _readFailures);
    internal void ReplyFailed() => Interlocked.Increment(ref _replyFailures);
    internal void RelayFailed() => Interlocked.Increment(ref _relayFailures);

    internal GatewayTrafficSnapshot Snapshot()
    {
        lock (_flows)
        {
            return new GatewayTrafficSnapshot
            {
                Current = _current,
                Peak = _peak,
                Created = _created,
                Released = _released,
                SentPackets = Interlocked.Read(ref _sentPackets),
                SentBytes = Interlocked.Read(ref _sentBytes),
                ReceivedPackets = Interlocked.Read(ref _receivedPackets),
                ReceivedBytes = Interlocked.Read(ref _receivedBytes),
                RepeatSends = Interlocked.Read(ref _repeatSends),
                OwnAddress = Interlocked.Read(ref _ownAddress),
                Malformed = Interlocked.Read(ref _malformed),
                Substituted = Interlocked.Read(ref _substituted),
                Unassigned = Interlocked.Read(ref _unassigned),
                Returns = Interlocked.Read(ref _returns),
                Blocked = Interlocked.Read(ref _blocked),
                OpenFailures = Interlocked.Read(ref _openFailures),
                SocketLimits = Interlocked.Read(ref _socketLimits),
                ResolveFailures = Interlocked.Read(ref _resolveFailures),
                SendFailures = Interlocked.Read(ref _sendFailures),
                AccessDenied = Interlocked.Read(ref _accessDenied),
                ReadFailures = Interlocked.Read(ref _readFailures),
                ReplyFailures = Interlocked.Read(ref _replyFailures),
                RelayFailures = Interlocked.Read(ref _relayFailures)
            };
        }
    }
}
