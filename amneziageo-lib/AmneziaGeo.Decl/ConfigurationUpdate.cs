namespace AmneziaGeo.Decl;

public sealed record ConfigurationUpdate(string Revision, string BaseRevision, IReadOnlyList<string> Fields)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresCoordination { get; init; }

    public static string Key(string name) => "configuration-update:" + name;
}
