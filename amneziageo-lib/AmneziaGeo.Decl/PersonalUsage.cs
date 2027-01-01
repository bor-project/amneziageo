using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalTraffic(long Download, long Upload)
{
    [JsonIgnore]
    public ulong Bytes => (ulong)Download + (ulong)Upload;

    internal bool Valid => Download >= 0 && Upload >= 0;
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalProfileUsage(Guid Id, long Download, long Upload);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record PersonalUsage(
    string Purpose,
    Guid Issuer,
    Guid Subscription,
    Guid Device,
    long Version,
    DateTimeOffset? AsOfUtc,
    bool Complete,
    PersonalTraffic Total,
    PersonalTraffic Current,
    PersonalProfileUsage[] Profiles)
{
    public const int Limit = 1024 * 1024;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Protocol { get; init; }

    /// <summary>
    /// Проверяет подписанные счётчики этой установки.
    /// </summary>
    public static PersonalUsage? Read(PersonalManifest manifest, byte[] envelope)
    {
        if (manifest.State != "allowed" || manifest.Device == Guid.Empty || manifest.Version < 1
            || XraySignedMessage.Document(envelope, Limit) is not { } signed)
        {
            return null;
        }

        var usage = XraySignedMessage.Read<PersonalUsage>(signed, manifest.Issuer, manifest.SigningKey, Limit, out _);
        if (usage is not { Purpose: "personal-usage-v1", Total.Valid: true, Current.Valid: true, Profiles: not null }
            || usage.Issuer != manifest.Issuer || usage.Subscription != manifest.Subscription
            || usage.Device != manifest.Device || usage.Version != manifest.Version || usage.Protocol != manifest.Protocol
            || usage.Current.Upload > usage.Total.Upload || usage.Current.Download > usage.Total.Download
            || usage.Profiles.Length > manifest.Items.Length)
        {
            return null;
        }

        var ids = manifest.Items.Select(item => item.Id).ToHashSet();
        var upload = usage.Current.Upload;
        var download = usage.Current.Download;
        foreach (var row in usage.Profiles)
        {
            if (row is null || !ids.Remove(row.Id)
                || row.Upload < 0 || row.Download < 0 || row.Upload > upload || row.Download > download)
            {
                return null;
            }

            upload -= row.Upload;
            download -= row.Download;
        }

        return usage;
    }

    public override string ToString() => Purpose;
}
