using System.Text.Json.Serialization;

namespace AmneziaGeo.Ipc;

/// <summary>
/// The agent's reply to a command.
/// </summary>
public sealed record IpcAck(
    bool Ok,
    string Message)
{
    /// <summary>
    /// The last completed update check when the agent deferred the operation.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? UpdateCheckAfter { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImportedConfig { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SubscriptionSaved { get; init; }
}
