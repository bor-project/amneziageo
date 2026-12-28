using System.Collections.ObjectModel;
using AmneziaGeo.Ui.Controls;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed class CatalogueGroup
{
    public SubscriptionItemViewModel? Source { get; init; }
    public bool Other => Source is null;
    public ObservableCollection<ConfigItemViewModel> Cards { get; } = [];
    public ObservableCollection<SubscriptionProfileViewModel> Uninstalled { get; } = [];

    internal void Update(IReadOnlyList<ConfigItemViewModel> cards)
    {
        if (!ListReorder<ConfigItemViewModel>.IsPreviewing(Cards)
            || Cards.Count != cards.Count || !Cards.All(cards.Contains))
        {
            Reconcile(Cards, cards);
        }

        if (Source is null)
        {
            return;
        }

        var installed = cards.Select(card => card.PersonalProfile).ToHashSet();
        var missing = Source.Profiles.Where(row => !installed.Contains(row)).ToArray();
        Reconcile(Uninstalled, missing);
    }

    internal static void Reconcile<T>(ObservableCollection<T> rows, IReadOnlyList<T> wanted)
        where T : class
    {
        for (var index = 0; index < wanted.Count; index++)
        {
            var next = wanted[index];
            if (index < rows.Count && ReferenceEquals(rows[index], next))
            {
                continue;
            }

            var from = rows.IndexOf(next);
            if (from < 0)
            {
                rows.Insert(index, next);
            }
            else
            {
                rows.Move(from, index);
            }
        }

        while (rows.Count > wanted.Count)
        {
            rows.RemoveAt(rows.Count - 1);
        }
    }
}
