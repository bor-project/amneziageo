namespace AmneziaGeo.Windows.App;

/// <summary>
/// Connection and notification state for the Windows tray.
/// </summary>
internal sealed record TrayStatus
{
    public required string BoundStatus { get; init; }
    public required bool Active { get; init; }
    public required string? SelectedTarget { get; init; }
    public required string? BoundTarget { get; init; }
    public required bool ConnectFailed { get; init; }
    public required bool DisconnectFailed { get; init; }
    public required bool ShowNotifications { get; init; }
    public required string UpdateUrl { get; init; }
    public required bool UpdateAvailable { get; init; }
    public required string UpdateVersion { get; init; }
    public required bool UpdateDownloaded { get; init; }
    public required bool UpdateInstalling { get; init; }
    public required bool UpdateDownloading { get; init; }
    public required int UpdateDownloadPercent { get; init; }
    public required bool UpdateDownloadFailed { get; init; }
    public required bool UpdateChecking { get; init; }
    public required bool UpdateCheckFailed { get; init; }
    public required int GeoUpdatedTick { get; init; }
    public required bool DnsUnreachable { get; init; }
    public required string? DnsFailureReason { get; init; }
    public required string? DnsConflictProcess { get; init; }
}
