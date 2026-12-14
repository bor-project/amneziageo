namespace AmneziaGeo.Ipc;

/// <summary>
/// A subscription and what the panel last reported about it, as the agent sees it.
/// </summary>
public sealed record SubscriptionEntry(
    string Name,
    string Url,
    string Title,
    int IntervalHours,
    long Upload,
    long Download,
    long Total,
    // Unix seconds, zero when the panel names no limit.
    long ExpiresAt,
    long CheckedAt,
    string LastError,
    int Configs,
    int Gone,
    // Whether the server holds another revision than the one read last.
    bool Stale = false,
    // The revision the server named last, empty when it named none.
    string Offered = "",
    // Why the server keeps the subscription off, and what the fault is about; empty while it does not.
    string Fault = "",
    string FaultDetail = "")
{
    public const string NeedsOriginal = "configuration-needs-original";

    public const string ConnectionInterrupted = "subscription-connection-interrupted";

    public static string ErrorMessage(string error) => error switch
    {
        NeedsOriginal => IpcMessage.Key("Agent_SubscriptionOriginalRequired"),
        ConnectionInterrupted => IpcMessage.Key("Agent_SubscriptionConnectionInterrupted"),
        _ => error,
    };
}
