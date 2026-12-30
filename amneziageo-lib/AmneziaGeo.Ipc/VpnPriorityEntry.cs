using System.Text.Json.Serialization;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Адрес узла для выбора приоритета VPN.
/// </summary>
public sealed record VpnPriorityEntry(string Id, string Host, int Port)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Alias { get; init; }

    public int DisplayOrder { get; init; }
    public bool CanSelect { get; init; } = true;
    public bool IsXray { get; init; }

    [JsonIgnore]
    public string DisplayAddress
    {
        get
        {
            var host = Host.Contains(':') ? $"[{Host.Trim('[', ']')}]" : Host;
            return FormattableString.Invariant($"{host}:{Port}");
        }
    }

    public static bool Usable(VpnPriorityEntry? node) =>
        node is { Id.Length: > 0 and <= 52, Host.Length: > 0 and <= 253, Port: > 0 and <= 65535 }
        && Uri.CheckHostName(node.Host) != UriHostNameType.Unknown
        && !node.Host.Any(c => c is '%' or '/' or '\\' or '@' or '?' or '#' || char.IsWhiteSpace(c) || char.IsControl(c));
}
