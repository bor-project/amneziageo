using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

[Collection("Culture")]
public sealed class PersonalUsageUiTests
{
    [Theory]
    [InlineData("ru", "ГБ", "Вся подписка", "Это устройство")]
    [InlineData("en", "GB", "Subscription total", "This device")]
    public void UsageShowsOnlyTheCurrentDeviceWithItsProfileTags(
        string language,
        string unit,
        string subscription,
        string device)
    {
        var before = Loc.Instance.Culture.TwoLetterISOLanguageName;
        try
        {
            Loc.Instance.SetCulture(language);
            var view = new SubscriptionItemViewModel(_ => Task.CompletedTask);
            var laptop = Device(false);
            view.ApplyPersonal(laptop, _ => Task.CompletedTask);
            Assert.True(view.HasUsage);
            Assert.NotEmpty(view.UsageTime);
            Assert.Empty(view.UsageStatus);
            Assert.Equal(4, view.Traffic.Count);
            var total = view.Traffic[0];
            Assert.Equal(subscription, total.Name);
            Assert.Equal($"6 {unit}", total.Volume);
            Assert.Equal($"↓ 5 {unit}    ↑ 1 {unit}", total.Directions);
            Assert.Equal(device, view.Traffic[1].Name);
            Assert.Equal($"5 {unit}", view.Traffic[1].Volume);
            var office = view.Traffic[2];
            Assert.Equal($"3 {unit}", office.Volume);
            var awg = Assert.Single(office.Tags);
            Assert.True(awg.IsAmneziaWg);
            var north = view.Traffic[3];
            Assert.Equal($"2 {unit}", north.Volume);
            var xray = Assert.Single(north.Tags);
            Assert.True(xray.IsXray);
            var phone = Device(true);
            view.ApplyPersonal(phone, _ => Task.CompletedTask);
            Assert.Equal(3, view.Traffic.Count);
            Assert.Equal($"6 {unit}", view.Traffic[0].Volume);
            Assert.Equal($"1 {unit}", view.Traffic[1].Volume);
            Assert.Equal($"1 {unit}", view.Traffic[2].Volume);
            Assert.DoesNotContain(view.Traffic, row => row.Name == "Office");
        }
        finally
        {
            Loc.Instance.SetCulture(before);
        }
    }

    [Fact]
    public void PartialAndMissingValuesDoNotLookLikeActualZero()
    {
        var view = new SubscriptionItemViewModel(_ => Task.CompletedTask);
        var source = Device(true);
        var zero = new PersonalTraffic(0, 0);
        var personal = source.Personal!;
        var usage = personal.Usage! with { Total = zero, Current = zero, Profiles = new Dictionary<Guid, PersonalTraffic>() };
        var current = source with { Personal = personal with { Usage = usage } };
        view.ApplyPersonal(current, _ => Task.CompletedTask);
        Assert.StartsWith("0 ", view.Traffic[0].Volume);
        Assert.StartsWith("0 ", view.Traffic[1].Volume);
        Assert.Equal("—", view.Traffic[2].Volume);
        var partial = usage with { Complete = false, Stale = true, AsOfUtc = null };
        var unavailable = source with { Personal = personal with { Usage = partial } };
        view.ApplyPersonal(unavailable, _ => Task.CompletedTask);
        Assert.All(view.Traffic, row => Assert.Equal("—", row.Volume));
        Assert.NotEmpty(view.UsageStatus);
        Assert.Empty(view.UsageTime);
        var unsupported = source with { Personal = personal with { Usage = null } };
        view.ApplyPersonal(unsupported, _ => Task.CompletedTask);
        Assert.Empty(view.Traffic);
        Assert.False(view.HasUsage);
    }

    private static SubscriptionEntry Device(bool phone)
    {
        const long unit = 1L << 30;
        const long two = 2 * unit;
        const long four = 4 * unit;
        const long five = 5 * unit;
        var total = new PersonalTraffic(five, unit);
        var device = phone ? new PersonalTraffic(unit, 0) : new PersonalTraffic(four, unit);
        var profiles = new List<PersonalProfileEntry>();
        var counters = new Dictionary<Guid, PersonalTraffic>();
        if (!phone)
        {
            Add("Office", "awg", two, unit);
        }

        var bytes = phone ? unit : two;
        Add("North", "xray", bytes, 0);
        var at = DateTimeOffset.FromUnixTimeSeconds(1760000000);
        var usage = new PersonalUsageEntry(at, true, false, total, device, counters);
        var status = new PersonalSubscriptionEntry("allowed", 1, 1, 1, 1, profiles) { Usage = usage };
        return new SubscriptionEntry("home", "https://example.test/", "Home", 0, 0, 0, 0, 0, 1, "", profiles.Count, 0)
        {
            Personal = status,
        };

        void Add(string name, string protocol, long download, long upload)
        {
            var id = Guid.NewGuid();
            var row = new PersonalProfileEntry(id, name, protocol, "applied", null, "");
            profiles.Add(row);
            counters[id] = new PersonalTraffic(download, upload);
        }
    }
}
