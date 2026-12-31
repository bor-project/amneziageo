using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class SubscriptionProfileViewModel : ViewModelBase
{
    private readonly Func<SubscriptionProfileViewModel, Task> _execute;

    /// <summary>
    /// ctor
    /// </summary>
    internal SubscriptionProfileViewModel(
        SubscriptionItemViewModel owner,
        PersonalProfileEntry entry,
        Func<SubscriptionProfileViewModel, Task> execute)
    {
        Owner = owner;
        _execute = execute;
        Entry = entry;
    }

    internal SubscriptionItemViewModel Owner { get; }
    internal ConfigurationUpdate? Update { get; private set; }
    public PersonalProfileEntry Entry { get; private set; }
    public IReadOnlyList<CardTag> Tags => SubscriptionWords.Tags(Entry.Protocol);
    public bool Reconnect { get; private set; }

    [ObservableProperty]
    private bool _busy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Attention))]
    [NotifyPropertyChangedFor(nameof(Failed))]
    [NotifyPropertyChangedFor(nameof(Label))]
    private string _actionError = string.Empty;

    public string DisplayName => string.IsNullOrWhiteSpace(Entry.Name) ? Loc.Instance.Get("Personal_Unnamed") : Entry.Name;
    public bool Failed => Entry.State == "failed" || ActionError.Length > 0;
    public bool Attention => Entry.State != "applied" || ActionError.Length > 0;
    public bool ShowInSettings => Entry.State is not ("applied" or "staged");
    public bool HasAction => Entry.State is "failed" or "available" || Entry.State == "staged" && Update is not null;

    public string Label => ActionError.Length > 0 ? ActionError : Entry.State switch
    {
        "failed" => SubscriptionWords.Error(Entry.Error),
        "staged" when Reconnect => Loc.Instance.Get("Personal_Reconnect"),
        _ => SubscriptionWords.State(Entry.State, true),
    };

    public string ActionText => Reconnect ? Loc.Instance.Get("Main_ReconnectApplyButton")
        : Loc.Instance.Get(Entry.State == "failed" ? "Update_Retry" : "Main_ConfigUpdateApply");

    internal void Apply(PersonalProfileEntry entry)
    {
        if (Entry == entry)
        {
            return;
        }

        Entry = entry;
        ActionError = string.Empty;
        OnPropertyChanged(nameof(Entry));
        OnPropertyChanged(nameof(Tags));
        RefreshLabels();
    }

    internal void Match(ConfigurationUpdate? update, bool running)
    {
        var reconnect = Entry.State == "staged" && running && update?.RequiresCoordination == true;
        var changed = Reconnect != reconnect || (Update is null) != (update is null);
        Update = update;
        Reconnect = reconnect;
        if (changed)
        {
            RefreshLabels();
        }
    }

    internal void RefreshLabels()
    {
        OnPropertyChanged(nameof(DisplayName));
        OnPropertyChanged(nameof(Attention));
        OnPropertyChanged(nameof(Failed));
        OnPropertyChanged(nameof(ShowInSettings));
        OnPropertyChanged(nameof(HasAction));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(ActionText));
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task Run() => _execute(this);
}

internal static class SubscriptionWords
{
    internal static IReadOnlyList<CardTag> Tags(string protocol)
    {
        var xray = protocol == "xray";
        var tag = ConfigItemViewModel.BuildProfileTag(xray);
        return [tag];
    }

    internal static string Error(string error)
    {
        var key = error switch
        {
            SubscriptionEntry.AdoptionConflict => "Personal_AdoptionConflict",
            SubscriptionEntry.ConnectionInterrupted => "Personal_Interrupted",
            SubscriptionEntry.PersonalUnavailable => "Personal_Unavailable",
            SubscriptionEntry.PersonalRetryLater => "Personal_RetryLater",
            XrayLinkCodec.ImportUnavailableMessageKey => XrayLinkCodec.ImportUnavailableMessageKey,
            "configuration-update-stale" => "Personal_Stale",
            "configuration-update-write-failed" => "Personal_WriteFailed",
            "configuration-update-invalid" => "Personal_Invalid",
            _ => "Personal_Failed",
        };
        return Loc.Instance.Get(key);
    }

    internal static string State(string state, bool profile = false)
    {
        var key = state switch
        {
            "allowed" => "Personal_Allowed",
            "pending" => profile ? "Personal_Waiting" : "Personal_Pending",
            "unpublished" => "Personal_Unpublished",
            "blocked" => "Personal_Blocked",
            "revoked" => "Personal_Revoked",
            "withdrawn" => "Personal_Withdrawn",
            "staged" => "Personal_Staged",
            "retained" => "Personal_Retained",
            "applied" => profile ? "Personal_Installed" : "Personal_Applied",
            "recovered" => "Personal_Recovered",
            "available" => "Personal_Available",
            "failed" => "Personal_Failure",
            _ => "Personal_Unknown",
        };
        return Loc.Instance.Get(key);
    }
}
