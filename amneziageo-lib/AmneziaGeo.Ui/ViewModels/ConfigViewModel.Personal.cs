using System.Collections.ObjectModel;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AmneziaGeo.Ui.ViewModels;

internal partial class ConfigViewModel
{
    public ObservableCollection<CatalogueGroup> Groups { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FlatConfigs))]
    private bool _grouped;

    public ObservableCollection<ConfigItemViewModel>? FlatConfigs => Grouped ? null : Configs;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowHistory))]
    [NotifyPropertyChangedFor(nameof(IsSectionCatalogue))]
    [NotifyPropertyChangedFor(nameof(SectionTitle))]
    [NotifyPropertyChangedFor(nameof(ShowCardGrid))]
    [NotifyPropertyChangedFor(nameof(ShowCardStack))]
    private SubscriptionItemViewModel? _history;

    public bool ShowHistory => History is not null;

    public SubscriptionProfileViewModel? OpenPersonalProfile =>
        Configs.FirstOrDefault(row => row.Name == OpenConfig)?.PersonalProfile;

    public string ApplyCaption => Loc.Instance.Get(OpenPersonalProfile?.Reconnect == true
        ? "Main_ReconnectApplyButton" : "Main_ConfigUpdateApply");

    [RelayCommand]
    private void OpenHistory(SubscriptionItemViewModel? source)
    {
        if (IsSectionCatalogue && source is { IsPersonal: true } && Subscriptions.Contains(source))
        {
            History = source;
            if (source.Personal?.State == "allowed")
            {
                var arguments = new[] { IpcContract.SubscriptionUsage, source.Name, source.Offered };
                _ = ReadSubscriptionsAsync(arguments);
            }
        }
    }

    private void SyncPersonalCatalogue()
    {
        if (History is { } current && (!current.IsPersonal || !Subscriptions.Contains(current)))
        {
            History = null;
        }

        var personal = Subscriptions.Where(row => row.IsPersonal).ToArray();
        if (personal.Length == 0 && !Grouped)
        {
            return;
        }

        var byConfig = new Dictionary<(string, string), SubscriptionProfileViewModel>();
        foreach (var source in personal)
        {
            foreach (var profile in source.Profiles)
            {
                if (profile.Entry.ConfigName.Length > 0)
                {
                    byConfig[(source.Name, profile.Entry.ConfigName)] = profile;
                }
            }
        }

        foreach (var card in Configs)
        {
            var profile = byConfig.GetValueOrDefault((card.Subscription, card.Name));
            card.PersonalProfile = profile;
            if (profile is not null)
            {
                _configurationUpdates.TryGetValue(card.Name, out var update);
                var running = _transportEntries.TryGetValue(card.Name, out var entry) && Running(entry.Status);
                profile.Match(update, running);
            }
        }

        var wanted = new List<CatalogueGroup>();
        if (personal.Length > 0)
        {
            var cards = Configs.ToLookup(row => row.PersonalProfile?.Owner);
            foreach (var source in personal)
            {
                AddGroup(source, cards[source]);
            }

            if (cards.Contains(null))
            {
                AddGroup(null, cards[null]);
            }
        }

        CatalogueGroup.Reconcile(Groups, wanted);
        Grouped = wanted.Count != 0;
        OnPropertyChanged(nameof(ShowNoConfigsHint));
        OnPropertyChanged(nameof(OpenPersonalProfile));
        OnPropertyChanged(nameof(ApplyCaption));

        void AddGroup(SubscriptionItemViewModel? owner, IEnumerable<ConfigItemViewModel> members)
        {
            var group = Groups.FirstOrDefault(item => item.Source == owner) ?? new CatalogueGroup { Source = owner };
            var ordered = members.ToArray();
            group.Update(ordered);
            wanted.Add(group);
        }
    }

    private async Task RunProfileAsync(SubscriptionProfileViewModel profile)
    {
        var owner = profile.Owner;
        if (owner.Busy || profile.Busy || SubscriptionsRefreshing || ApplyingConfigurationUpdate
            || !Subscriptions.Contains(owner) || !owner.Profiles.Contains(profile) || !profile.HasAction)
        {
            return;
        }

        profile.Busy = true;
        owner.Busy = true;
        profile.ActionError = string.Empty;
        var entry = profile.Entry;
        try
        {
            if (entry.State == "staged")
            {
                if (HasUnsavedChanges || profile.Update is not { } update
                    || !_configurationUpdates.TryGetValue(entry.ConfigName, out var pending) || pending != update)
                {
                    return;
                }

                await ApplyConfigurationUpdateAsync(entry.ConfigName, pending.Revision, pending.BaseRevision);
                profile.ActionError = ConfigurationUpdateError;
            }
            else
            {
                var id = entry.Id.ToString("D");
                var command = new IpcCommand(IpcContract.OpRetrySubscriptionProfile, [owner.Name, id]);
                var ack = await Ask(command, raw: true);
                if (ack is not { Ok: true } && entry == profile.Entry)
                {
                    profile.ActionError = ack is null
                        ? Loc.Instance.Get("Personal_Interrupted") : SubscriptionWords.Error(entry.Error);
                }
            }

            await LoadSubscriptionsAsync();
        }
        finally
        {
            profile.Busy = false;
            owner.Busy = false;
        }
    }

    internal ObservableCollection<ConfigItemViewModel> CardsFor(ConfigItemViewModel picked)
    {
        return Groups.FirstOrDefault(group => group.Cards.Contains(picked))?.Cards ?? Configs;
    }

    private void MergeGroupOrder()
    {
        foreach (var group in Groups)
        {
            var members = group.Cards.ToHashSet();
            var positions = Enumerable.Range(0, Configs.Count).Where(i => members.Contains(Configs[i])).ToArray();
            if (positions.Length != group.Cards.Count)
            {
                continue;
            }

            for (var index = 0; index < positions.Length; index++)
            {
                var position = positions[index];
                var next = group.Cards[index];
                if (Configs[position] != next)
                {
                    var from = Configs.IndexOf(next);
                    Configs.Move(from, position);
                    Configs.Move(position + 1, from);
                }
            }
        }
    }
}
