using System.Text.RegularExpressions;

namespace AmneziaGeo.Dal;

/// <summary>
/// Сопоставляет профили во всех разделах одного архива.
/// </summary>
internal sealed class DiagnosticAliases
{
    private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
    private readonly Regex? _names;

    /// <summary>
    /// ctor
    /// </summary>
    public DiagnosticAliases(IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (name.Length > 0)
            {
                _aliases.TryAdd(name, $"profile-{_aliases.Count + 1:D3}");
            }
        }

        if (_aliases.Count > 0)
        {
            var ordered = _aliases.Keys.OrderByDescending(name => name.Length).Select(Regex.Escape);
            var alternatives = string.Join('|', ordered);
            _names = new Regex($@"(?<!\w)(?:{alternatives})(?!\w)", RegexOptions.CultureInvariant);
        }
    }

    public string Name(string name) => _aliases.GetValueOrDefault(name, "unknown");

    public string Sanitize(string text)
    {
        var redacted = DiagnosticsBundle.Redact(text);
        return _names?.Replace(redacted, match => _aliases[match.Value]) ?? redacted;
    }
}
