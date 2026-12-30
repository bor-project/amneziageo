namespace AmneziaGeo.Geo;

public interface IPersonalRecoveryTransport
{
    bool IsHolding((Guid Issuer, Guid Subscription) source);

    ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct);
}
