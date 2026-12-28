using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;

namespace AmneziaGeo.Ui.ViewModels;

internal sealed partial class SubscriptionItemViewModel
{
    public bool HasUsage => Personal?.Usage is not null;

    public string DetailsLabel => HasUsage ? Loc.Instance.Get("Personal_Details") : Loc.Instance.Get("Personal_History");

    public string UsageTime
    {
        get
        {
            if (Personal?.Usage?.AsOfUtc is not { } at)
            {
                return string.Empty;
            }

            var seconds = at.ToUnixTimeSeconds();
            var local = Moment(seconds);
            return Loc.Instance.Get("Personal_UsageAt", local);
        }
    }

    public string UsageStatus => Personal?.Usage switch
    {
        { Complete: false, Stale: true } => Loc.Instance.Get("Personal_UsageStalePartial"),
        { Complete: false } => Loc.Instance.Get("Personal_UsagePartial"),
        { Stale: true } => Loc.Instance.Get("Personal_UsageStale"),
        _ => string.Empty,
    };

    public IReadOnlyList<SubscriptionTrafficRow> Traffic { get; private set; } = [];

    private void RefreshUsage()
    {
        var rows = new List<SubscriptionTrafficRow>();
        if (Personal?.Usage is { } usage)
        {
            var owner = Loc.Instance.Get("Personal_UsageTotal");
            var device = Loc.Instance.Get("Personal_UsageCurrent");
            Add(owner, usage.Total);
            Add(device, usage.Current);
            foreach (var profile in Profiles)
            {
                if (profile.Entry.State is "withdrawn" or "retained")
                {
                    continue;
                }

                usage.Profiles.TryGetValue(profile.Entry.Id, out var traffic);
                Add(profile.DisplayName, traffic, profile.Entry.Protocol);
            }

            void Add(string name, PersonalTraffic? traffic, string protocol = "")
            {
                var value = SubscriptionTrafficRow.Create(name, traffic, usage.Complete, protocol);
                rows.Add(value);
            }
        }

        if (!Traffic.SequenceEqual(rows))
        {
            Traffic = rows;
            OnPropertyChanged(nameof(Traffic));
        }

        OnPropertyChanged(nameof(HasUsage));
        OnPropertyChanged(nameof(UsageTime));
        OnPropertyChanged(nameof(UsageStatus));
        OnPropertyChanged(nameof(DetailsLabel));
    }
}

internal sealed record SubscriptionTrafficRow(
    string Name,
    string Protocol,
    string Volume,
    string Directions)
{
    public bool Profile => Protocol.Length > 0;
    public IReadOnlyList<CardTag> Tags => Profile ? SubscriptionWords.Tags(Protocol) : [];

    internal static SubscriptionTrafficRow Create(
        string name,
        PersonalTraffic? traffic,
        bool complete,
        string protocol)
    {
        if (traffic is null || !complete && traffic.Bytes == 0)
        {
            return new SubscriptionTrafficRow(name, protocol, "—", string.Empty);
        }

        var bytes = traffic.Bytes;
        var volume = Format(bytes);
        var received = (ulong)traffic.Download;
        var sent = (ulong)traffic.Upload;
        var download = Format(received);
        var upload = Format(sent);
        var directions = Loc.Instance.Get("Personal_UsageDirections", download, upload);
        return new SubscriptionTrafficRow(name, protocol, volume, directions);
    }

    private static string Format(ulong bytes)
    {
        var units = Loc.Instance.Get("Personal_UsageUnits");
        var labels = units.Split('|');
        var size = (decimal)bytes;
        var unit = 0;
        while (size >= 1024 && unit < labels.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        var number = size.ToString("0.##", Loc.Instance.Culture);
        return $"{number} {labels[unit]}";
    }
}
