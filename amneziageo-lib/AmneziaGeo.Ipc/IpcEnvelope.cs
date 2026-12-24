using System.Text.Json.Serialization;

namespace AmneziaGeo.Ipc;

/// <summary>
/// A single newline-delimited JSON message exchanged over the pipe.
/// </summary>
public sealed record IpcEnvelope(
    string Type,
    StatusSnapshot? Snapshot = null,
    IpcCommand? Command = null,
    IpcAck? Ack = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LinkUpdate? Link = null);

/// <summary>
/// A link measurement for a visible card.
/// </summary>
public sealed record LinkUpdate(string Watch, string Config, LinkNow Now);
