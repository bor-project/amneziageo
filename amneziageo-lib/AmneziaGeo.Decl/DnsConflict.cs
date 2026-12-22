namespace AmneziaGeo.Decl;

public static class DnsConflict
{
    public static bool HasProgramName(string? process) =>
        !string.IsNullOrWhiteSpace(process) &&
        !(process.StartsWith("PID ", StringComparison.OrdinalIgnoreCase) && uint.TryParse(process.AsSpan(4), out _));
}
