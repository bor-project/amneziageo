using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

internal static class PolicySamples
{
    private const string Example = """
        {
          "issuer": "7bd36178-61c7-4a69-8c81-015cededa354",
          "profile": "awg/3/45",
          "protocol": "awg",
          "revision": 7,
          "sections": [
            {
              "id": "hold",
              "version": 1,
              "required": true,
              "hash": "bb1dbd83b18f2718b16a0b4017eb0906bf4f7f51b0685cf0dd717034c70dae2d",
              "value": "1"
            },
            {
              "id": "inbound",
              "version": 1,
              "required": true,
              "hash": "a2b4da20ecf94d4ee33cff7ff521ebe74acc5a411107b8f56e4ffb562d7c600f",
              "value": "0"
            },
            {
              "id": "ipv6",
              "version": 1,
              "required": false,
              "hash": "2f29e5cd18f44aaf802e53385adda6dee6e30aef73751ed96c5246f81882716e",
              "value": "auto"
            },
            {
              "id": "mtu",
              "version": 1,
              "required": false,
              "hash": "077703665b2dc685e4b67e58d1b92b195b820ef10e38fc1efe5915c17defceed",
              "value": "1350"
            },
            {
              "id": "routing",
              "version": 1,
              "required": true,
              "hash": "2c3ea428581319fbdcc180882bf72cc7e0f6c61dc8af639e4c11506d242c2f11",
              "value": "0"
            }
          ]
        }
        """;

    public static ProfilePolicy Sample()
    {
        return ProfilePolicy.Decode(Example) ?? throw new InvalidOperationException();
    }

    public static ProfilePolicy Personal(
        Guid issuer,
        Guid id,
        string protocol,
        long revision,
        params ProfileSection[] sections)
    {
        var name = id.ToString("D");
        return new ProfilePolicy(issuer, name, protocol, revision, sections);
    }

    public static ProfileSection Section(
        string id,
        string value,
        bool required = true)
    {
        var flag = required ? "1" : "0";
        var canonical = $"{id}\n1\n{flag}\n{value}";
        var hash = XraySignedMessage.Digest(canonical);
        return new ProfileSection(id, 1, required, hash, value);
    }

    public static HelloReply Reply(ProfilePolicy policy)
    {
        var payload = JsonSerializer.SerializeToElement(policy, JsonSerializerOptions.Web);
        var features = new Dictionary<string, JsonElement> { [ProfilePolicy.Feature] = payload };
        var offer = new ServerOffer("1", "test", features);
        return new HelloReply(offer, true);
    }
}

#pragma warning disable xUnit1030
public sealed partial class ServerOffersTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProfilePolicyRetainsConcurrentUpdateOnLateAnswer(bool heard)
    {
        var ct = TestContext.Current.CancellationToken;
        var slow = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new ServerOffers(_store, ask: (_, _) =>
        {
            started.TrySetResult();
            return slow.Task;
        });
        var request = late.AskAsync("office", Text, ct);
        var timeout = TimeSpan.FromSeconds(10);
        await started.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        var first = PolicySamples.Sample();
        var latest = first with { Revision = 9 };
        var accepted = PolicySamples.Reply(latest);
        var fresh = new ServerOffers(_store, ask: (_, _) => Task.FromResult(accepted));
        await fresh.AskAsync("office", Text, ct).ConfigureAwait(false);
        var answer = heard ? PolicySamples.Reply(first) : new HelloReply(null, false);
        slow.SetResult(answer);
        var actual = await request.WaitAsync(timeout, ct).ConfigureAwait(false);
        Assert.True(actual.PolicyPending);
        var stored = await late.OfferAsync("office", Text, ct).ConfigureAwait(false);
        Assert.Equal(9, stored.Policy?.Revision);
        Assert.True(stored.PolicyPending);
    }

    [Fact]
    public async Task ProfilePolicyTracksRevisionAndRejectsLateOrCorruptResponses()
    {
        var ct = TestContext.Current.CancellationToken;
        var sample = PolicySamples.Sample();
        var current = PolicySamples.Reply(sample);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(current));
        var changes = new List<string>();
        offers.RoutesChanged += changes.Add;
        var office = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var local = new ConfigTransport("office", false, AllowInbound: true, HoldTraffic: false);
        var settings = ClientProfileSettings.Resolve("office", Text, local, null, office);
        var locked = ProfileChoice.Inbound | ProfileChoice.Routing | ProfileChoice.Hold;
        Assert.Equal(locked, settings.Locked);
        Assert.Equal(1350, settings.Transport?.Mtu);
        Assert.False(settings.Transport?.AllowInbound);
        Assert.False(settings.Transport?.UseRouting);
        Assert.True(settings.Transport?.HoldTraffic);

        var newer = sample with { Revision = 8 };
        current = PolicySamples.Reply(newer);
        var same = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        Assert.Equal(8, same.Policy?.Revision);
        Assert.Single(changes);
        var invalid = sample.Sections[0] with { Value = "0" };
        var future = sample.Sections[0] with { Version = 2 };
        var mtu = PolicySamples.Section("mtu", "1390");
        var other = Guid.NewGuid();
        var failures = new[]
        {
            sample,
            newer with { Sections = [mtu] },
            newer with { Revision = 9, Sections = [mtu, invalid] },
            newer with { Revision = 9, Sections = [future] },
            newer with { Revision = 9, Sections = [mtu, mtu] },
            newer with { Revision = 9, Issuer = other },
            newer with { Revision = 9, Profile = "awg/3/46" },
        };
        foreach (var bad in failures)
        {
            current = PolicySamples.Reply(bad);
            var rejected = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
            Assert.True(rejected.PolicyPending);
            Assert.Equal(8, rejected.Policy?.Revision);
            Assert.True(newer.SameContent(rejected.Policy));
        }

        Assert.Single(changes);
        current = new HelloReply(null, false);
        await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var reopened = new ServerOffers(_store);
        var cached = await reopened.OfferAsync("office", Text, ct).ConfigureAwait(false);
        Assert.True(cached.PolicyPending);
        Assert.Equal(8, cached.Policy?.Revision);
        var otherProfile = await reopened.OfferAsync("other", Text, ct).ConfigureAwait(false);
        Assert.Null(otherProfile.Policy);

        var released = newer with { Revision = 9, Sections = [] };
        current = PolicySamples.Reply(released);
        var changed = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var restored = ClientProfileSettings.Resolve("office", Text, local, null, changed);
        Assert.False(changed.PolicyPending);
        Assert.Equal(ProfileChoice.None, restored.Locked);
        Assert.Equal(local, restored.Transport);
        Assert.Equal(2, changes.Count);
    }

    [Fact]
    public async Task ProfilePolicyPreservesPreferencesAndRejectsForbiddenCommands()
    {
        var ct = TestContext.Current.CancellationToken;
        var sample = PolicySamples.Sample();
        var reply = PolicySamples.Reply(sample);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var local = new ConfigTransport("office", false, AllowInbound: true, HoldTraffic: false) { Ipv6Mode = Ipv6Mode.Auto };
        var requested = local with { MtuMode = MtuMode.Custom, Mtu = 1350, AllowInbound = false, UseRouting = false, UseRouter = false };
        var merged = await ProfileTransportEdits.MergeAsync(_store, local, requested, 9, Text, ct).ConfigureAwait(false);
        var expected = local with { UseRouter = false };
        Assert.Equal(expected, merged);
        var denied = requested with { UseRouting = true };
        var rejected = await ProfileTransportEdits.MergeAsync(_store, local, denied, 9, Text, ct).ConfigureAwait(false);
        Assert.Null(rejected);
        var hold = await ProfileTransportEdits.HoldAsync(_store, local, false, Text, ct).ConfigureAwait(false);
        Assert.Null(hold);
        var chosen = requested with { MtuMode = MtuMode.Auto, Mtu = 0 };
        var saved = await ProfileTransportEdits.MergeAsync(_store, local, chosen, 9, Text, ct).ConfigureAwait(false);
        Assert.Equal(ProfileChoice.Mtu, saved?.Choices);
        await _store.SetConfigTransportAsync(saved!, ct).ConfigureAwait(false);
        var mtu = PolicySamples.Section("mtu", "1480");
        var enforced = sample with { Revision = 8, Sections = [mtu] };
        reply = PolicySamples.Reply(enforced);
        var required = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var edited = saved! with { Mtu = 1300, MtuMode = MtuMode.Custom };
        await _store.SetConfigTransportAsync(edited, ct).ConfigureAwait(false);
        var changed = await _store.GetConfigTransportAsync("office", ct).ConfigureAwait(false);
        var protectedSettings = ClientProfileSettings.Resolve("office", Text, changed, null, required);
        Assert.Equal(1480, protectedSettings.Transport?.Mtu);
        var loosened = sample with { Revision = 9 };
        reply = PolicySamples.Reply(loosened);
        var suggested = await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var optional = ClientProfileSettings.Resolve("office", Text, saved, null, suggested);
        Assert.Equal(MtuMode.Auto, optional.Transport?.MtuMode);
        var previous = ClientProfileSettings.Resolve("office", Text, changed, null, suggested);
        Assert.Equal(1300, previous.Transport?.Mtu);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProfilePolicyLocksOnlyManagedControls(bool xray)
    {
        var policy = PolicySamples.Sample();
        var reply = PolicySamples.Reply(policy);
        var details = ConfigPolicy.From(reply.Offer);
        var locked = ProfileChoice.Hold | ProfileChoice.Routing;
        var entry = new ConfigEntry("a", "node.example", false, "idle", [],
            IsXray: xray, LockedSettings: locked, UseRouting: false, Policy: details);
        var connection = new NullAgentConnection();
        var vm = new ConfigTransportViewModel(connection, "a", false, 0, false);
        vm.ApplyProfile(entry);
        Assert.True(vm.HasPolicySource);
        Assert.Contains("node.example", vm.PolicySource);
        Assert.True(vm.HasMandatorySettings);
        Assert.True(vm.HasSuggestedSettings);
        Assert.False(vm.HoldEditable);
        Assert.False(vm.RoutingEditable);
        Assert.True(vm.MtuEditable);
        Assert.False(vm.UseRouting);
        var before = entry with { UseRouting = true, LockedSettings = ProfileChoice.None, Policy = null };
        vm.ApplyProfile(before);
        Assert.True(vm.HoldEditable);
        Assert.True(vm.RoutingEditable);
        Assert.True(vm.UseRouting);
        Assert.False(vm.HasPolicySource);
        Assert.False(vm.IsDirty);
    }
}
#pragma warning restore xUnit1030
