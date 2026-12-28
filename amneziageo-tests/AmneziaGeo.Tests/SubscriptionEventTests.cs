using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class SubscriptionEventTests
{
    private const string Source = "office";

    [Fact]
    public void EmptyPersonalSubscriptionUpdatesOncePerChangeAndAfterResume()
    {
        using var link = new Link();
        var preferences = new UiPreferences();
        var window = new MainWindowViewModel(link, preferences);
        var catalogue = window.Config;
        var pending = new PersonalSubscriptionState("private", Guid.Empty, 1, "pending", "payload");
        var source = new Subscription(Source, "https://vpn.example/") { Personal = pending };
        var first = Snapshot(source);
        link.Answer(source);
        catalogue.Apply(first);
        var item = Assert.Single(catalogue.Subscriptions);
        var reads = link.Reads;
        Assert.Empty(catalogue.Configs);

        var traffic = first with { Active = !first.Active };
        catalogue.Apply(traffic);
        Assert.Equal(reads, link.Reads);

        var failed = source with { LastError = SubscriptionEntry.ConnectionInterrupted };
        var next = Snapshot(failed);
        link.Answer(failed);
        catalogue.Apply(next);
        Assert.Equal(reads + 1, link.Reads);
        var existing = Assert.Single(catalogue.Subscriptions);
        Assert.Same(item, existing);
        Assert.Equal(failed.LastError, existing.LastError);

        catalogue.SetSubscriptionReadsEnabled(false);
        var ready = pending with { State = "allowed", Version = 2 };
        var restored = source with { Personal = ready };
        var approved = Snapshot(restored);
        link.Answer(restored);
        catalogue.Apply(approved);
        Assert.Equal(reads + 1, link.Reads);
        catalogue.SetSubscriptionReadsEnabled(true);
        Assert.Equal(reads + 2, link.Reads);
        Assert.Empty(item.LastError);
        Assert.Equal("allowed", item.Personal?.State);

        catalogue.Reset();
        catalogue.Apply(approved);
        Assert.Single(catalogue.Subscriptions);
        link.Entries = [];
        var removed = Snapshot(null);
        catalogue.Apply(removed);
        Assert.Empty(catalogue.Subscriptions);
    }

    [Fact]
    public void StaleHomeCardTracksNewRevisionWithoutReadingEverySnapshot()
    {
        using var link = new Link();
        var skipped = ConfigUpdateSkips.Skip([(Source, "r2")]);
        var preferences = new UiPreferences { SkippedConfigUpdates = skipped };
        var window = new MainWindowViewModel(link, preferences);
        var card = new ConfigEntry("home", "vpn.example:51820", false, ConnectionStatus.Disconnected, [],
            Subscription: Source, SubscriptionStale: true);
        var source = new Subscription(Source, "https://vpn.example", Revision: "r1", Offered: "r2");
        var first = Snapshot(source, card);
        link.Answer(source);
        window.Config.Apply(first);
        var reads = link.Reads;
        Assert.False(window.Home.ShowConfigUpdate);

        var changed = source with { Offered = "r3" };
        var next = Snapshot(changed, card);
        link.Answer(changed);
        window.Config.Apply(next);
        window.Config.Apply(next);
        Assert.Equal(reads + 1, link.Reads);
        Assert.True(window.Home.ShowConfigUpdate);
    }

    [Fact]
    public void ProfileProgressChangesStampWhileCredentialsStayPrivate()
    {
        var state = new PersonalSubscriptionState("private", Guid.Empty, 1, "allowed", "payload");
        var source = new Subscription(Source, "https://vpn.example") { Personal = state };
        var current = new PersonalProfileState(Guid.Empty, "xray", 1, "r1", 1);
        var profile = new SubscriptionProfile("one", 0) { Personal = current };
        var member = new SubscriptionMember(Source, "key", "home") { Profile = profile };
        var original = SubscriptionStamp.Compute([source], [member]);
        var replaced = state with { Invitation = "other", Envelope = "different" };
        var hidden = current with { PendingFile = "private", CredentialHash = "private" };
        var privateSource = source with { Personal = replaced };
        var privateProfile = profile with { Personal = hidden };
        var privateMember = member with { Profile = privateProfile };
        var unchanged = SubscriptionStamp.Compute([privateSource], [privateMember]);
        Assert.Equal(original, unchanged);

        var staged = current with { PendingRevision = "r2" };
        var stagedProfile = profile with { Personal = staged };
        var stagedMember = member with { Profile = stagedProfile };
        var pending = SubscriptionStamp.Compute([source], [stagedMember]);
        var failed = state with { ItemErrors = "failed" };
        var error = source with { Personal = failed };
        var afterError = SubscriptionStamp.Compute([error], [member]);
        var reported = state with { ReportedVersion = 1 };
        var acknowledged = source with { Personal = reported };
        var afterReport = SubscriptionStamp.Compute([acknowledged], [member]);
        Assert.NotEqual(original, pending);
        Assert.NotEqual(original, afterError);
        Assert.NotEqual(original, afterReport);

        var snapshot = Snapshot(source);
        var json = JsonSerializer.Serialize(snapshot, IpcJson.Options);
        Assert.DoesNotContain("private", json);
        Assert.DoesNotContain("payload", json);
        var copy = JsonSerializer.Deserialize<StatusSnapshot>(json, IpcJson.Options);
        Assert.Equal(snapshot.SubscriptionStamp, copy?.SubscriptionStamp);
    }

    private static StatusSnapshot Snapshot(Subscription? source, params ConfigEntry[] cards)
    {
        var sources = source is null ? Array.Empty<Subscription>() : new[] { source };
        var stamp = SubscriptionStamp.Compute(sources, []);
        return new StatusSnapshot("1", null, cards) { SubscriptionStamp = stamp };
    }

    private sealed class Link : IAgentConnection
    {
        public int Reads { get; private set; }
        public SubscriptionEntry[] Entries { get; set; } = [];

        public void Answer(Subscription source)
        {
            var data = source.Personal;
            var personal = data is null ? null : new PersonalSubscriptionEntry(data.State, data.Version, 0, 0, 0, []);
            var entry = new SubscriptionEntry(source.Name, source.Url, "", 0, 0, 0, 0, 0, 0, source.LastError, 0, 0,
                Stale: source.Stale, Offered: source.Offered)
            {
                Personal = personal,
            };
            Entries = [entry];
        }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            var payload = string.Empty;
            if (command.Op == IpcContract.OpListSubscriptions)
            {
                Reads++;
                payload = JsonSerializer.Serialize(Entries, IpcJson.Options);
            }

            var reply = new IpcAck(true, payload);
            return Task.FromResult(reply);
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }
    }
}
