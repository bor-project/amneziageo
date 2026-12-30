namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Проверяет доступ для одной попытки подключения.
/// </summary>
public interface IVpnAdmission
{
    Task<string> AuthorizeAsync(
        VpnRequest request,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect,
        CancellationToken ct);
}
