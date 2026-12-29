using AmneziaGeo.Decl;

namespace AmneziaGeo.Dal;

public enum BundleNotifications
{
    Unsupported,
    Off,
    On,
    Brief,
    Full,
}

/// <summary>
/// Передаёт доступные настройки агента и состояние туннелей.
/// </summary>
public sealed record BundleConnections(
    string? Selected,
    IReadOnlyDictionary<string, BundleSession> Sessions,
    bool MultiServer,
    bool? SurviveReboot,
    bool Reconnect,
    int RetrySeconds,
    bool? OtherVpn,
    BundleNotifications Notifications,
    Func<ConfigTransport?, string, int> ResolveMtu,
    Func<string, IReadOnlyList<string>> ReadDns,
    bool RouterAvailable = false,
    bool InboundAvailable = true);

/// <summary>
/// Описывает состояние подключения без адресов и реквизитов прокси.
/// </summary>
public sealed record BundleSession(bool Connected, bool? ProxyActive, string RoutingMode)
{
    public static BundleSession Capture(
        bool connected,
        RunningTransportProxy? transport,
        string mode)
    {
        var proxy = transport is null ? default(bool?) : transport.Reference is not null;
        return new BundleSession(connected, proxy, mode);
    }
}
