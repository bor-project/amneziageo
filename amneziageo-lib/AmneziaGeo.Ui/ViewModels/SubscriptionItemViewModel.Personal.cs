using System.Collections.ObjectModel;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class SubscriptionItemViewModel
{
    [ObservableProperty]
    private string _address = string.Empty;

    [ObservableProperty]
    private string _actionError = string.Empty;

    public PersonalSubscriptionEntry? Personal { get; private set; }

    public ObservableCollection<SubscriptionProfileViewModel> Profiles { get; } = [];

    public bool IsPersonal => Personal is not null;

    private bool IsProfileError => Personal?.Profiles.Any(row => row.Error == LastError) == true;

    public string VersionText
    {
        get
        {
            if (Personal is not { } entry)
            {
                return string.Empty;
            }

            return entry.Version == entry.AppliedVersion || entry.AppliedVersion == 0
                ? Loc.Instance.Get("Personal_Version", entry.Version)
                : Loc.Instance.Get("Personal_VersionChange", entry.AppliedVersion, entry.Version);
        }
    }

    public string LastSuccess => Personal is { LastSuccessAt: > 0 } entry
        ? Checked(entry.LastSuccessAt) : string.Empty;

    public string AppliedTime => Personal is { AppliedAt: > 0 } entry ? Moment(entry.AppliedAt) : string.Empty;

    public string Versions
    {
        get
        {
            if (Personal is not { } entry)
            {
                return string.Empty;
            }

            var applied = VersionLabel(entry.AppliedVersion);
            var reported = VersionLabel(entry.ReportedVersion);
            return Loc.Instance.Get("Personal_Versions", entry.Version, applied, reported);
        }
    }

    private static string VersionLabel(long version) => version > 0 ? version.ToString() : "—";

    public string AppliedWhen
    {
        get
        {
            var time = AppliedTime;
            return time.Length == 0 ? string.Empty : Loc.Instance.Get("Personal_LastApplied", time);
        }
    }

    public string Summary => Personal switch
    {
        null => string.Empty,
        { State: not "allowed" } status => SubscriptionWords.State(status.State),
        { } status when status.Profiles.Any(row => row.State == "failed") => Loc.Instance.Get("Personal_Partial"),
        { } status when status.Profiles.Any(row => row.State == "staged") => Loc.Instance.Get("Personal_Staged"),
        { } status when status.Profiles.Any(row => row.State == "pending") => Loc.Instance.Get("Personal_Waiting"),
        { } status when status.Version != status.AppliedVersion => Loc.Instance.Get("Personal_Available"),
        { } status when status.Version != status.ReportedVersion => Loc.Instance.Get("Personal_Confirming"),
        _ => Loc.Instance.Get("Personal_Current"),
    };

    public IReadOnlyList<SubscriptionChange> Changes { get; private set; } = [];

    public bool HasChanges => Changes.Count > 0;

    internal void ApplyPersonal(
        SubscriptionEntry entry,
        Func<SubscriptionProfileViewModel, Task> execute)
    {
        var before = Personal;
        var current = entry.Personal;
        if (before is null && current is null)
        {
            return;
        }

        Personal = current;
        Address = current is null ? string.Empty : PublicAddress(entry.Url);
        var profiles = current?.Profiles ?? [];
        var existing = Profiles.ToDictionary(row => row.Entry.Id);
        var ordered = new List<SubscriptionProfileViewModel>(profiles.Count);
        foreach (var profile in profiles)
        {
            if (!existing.TryGetValue(profile.Id, out var row))
            {
                row = new SubscriptionProfileViewModel(this, profile, execute);
            }
            else
            {
                row.Apply(profile);
            }

            ordered.Add(row);
        }

        CatalogueGroup.Reconcile(Profiles, ordered);
        var historyChanged = before is null || current is null || !before.History.SequenceEqual(current.History);
        RefreshPersonalLabels(historyChanged);
    }

    private void RefreshPersonalLabels(bool refreshHistory = true)
    {
        if (refreshHistory)
        {
            Changes = Personal?.History.Select(SubscriptionChange.From).ToArray() ?? [];
            OnPropertyChanged(nameof(Changes));
            OnPropertyChanged(nameof(HasChanges));
            foreach (var row in Profiles)
            {
                row.RefreshLabels();
            }
        }

        RefreshUsage();
        OnPropertyChanged(nameof(Personal));
        OnPropertyChanged(nameof(IsPersonal));
        OnPropertyChanged(nameof(Versions));
        OnPropertyChanged(nameof(AppliedWhen));
        OnPropertyChanged(nameof(VersionText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(LastSuccess));
        OnPropertyChanged(nameof(AppliedTime));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ErrorText));
    }

    private static string Checked(long at)
    {
        var time = Moment(at);
        return Loc.Instance.Get("Personal_Checked", time);
    }

    private static string PublicAddress(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0)
        {
            return string.Empty;
        }

        return uri.GetLeftPart(UriPartial.Path);
    }
}

internal sealed record SubscriptionChange(string Time, string Version, string Name, string Label, IReadOnlyList<CardTag> Tags)
{
    internal static SubscriptionChange From(PersonalHistoryEntry entry)
    {
        var profile = entry.Protocol is "awg" or "xray";
        var tags = profile ? SubscriptionWords.Tags(entry.Protocol) : [];
        var time = SubscriptionItemViewModel.Moment(entry.At);
        var version = Loc.Instance.Get("Personal_Version", entry.Version);
        var label = SubscriptionWords.State(entry.State, profile);
        return new SubscriptionChange(time, version, entry.Name, label, tags);
    }
}
