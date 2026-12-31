using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    private static readonly string VpnText = Publisher.Text("one");

    private static (LinkedNode Node, VpnEntry Entry) Reserve(Publisher remote, string host = "remote.example.net",
        string? psk = null, long? revision = null)
    {
        var source = remote.Catalog(4, "one");
        var node = new LinkedNode(source.Issuer, "amnezia", "7", host, 54123, "amneziawg", true, remote.Key,
            remote.Now.AddHours(1).UtcTicks);
        var profile = new LinkedProfile(4, source.ClientKey, Curve25519.PublicOf(ClientKey(host)), host, node.Port,
            ["10.10.0.4/32"], ["0.0.0.0/0"], ["10.10.0.1"], 1370, 15);
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile, Wire)));
        var shared = Curve25519.Product(Curve25519.Bytes(ClientKey("one")), Curve25519.Bytes(profile.ServerPublicKey));
        var binding = HMACSHA256.HashData(shared, Encoding.UTF8.GetBytes("profile-keys-v1:" + (psk ?? ClientKey("newpsk"))));
        var stamp = new ProfileStamp("profile-v1", source.Issuer, source.Subscription, 4, 7,
            revision ?? remote.Now.UtcTicks, "amnezia", digest, Convert.ToHexStringLower(binding));
        return (node, new VpnEntry(node.Server, node.Id, profile with { Proof = remote.Sign(stamp) }));
    }

    private async Task KeepVpnAsync(LinkedNodes nodes, params VpnEntry[] entries)
    {
        var ct = TestContext.Current.CancellationToken;
        if (await _store.GetConfigTextAsync("one", ct).ConfigureAwait(false) is null)
        {
            await _store.SaveConfigAsync("one", VpnText, ct).ConfigureAwait(false);
        }

        var features = new Dictionary<string, JsonElement>
        {
            [LinkedNodes.Feature] = JsonSerializer.SerializeToElement(nodes, Wire),
            [LinkedNodes.VpnFeature] = JsonSerializer.SerializeToElement(new VpnEntries(nodes.Revision, entries), Wire),
        };

        await ServerOfferStore.WriteAsync(_store, "one", ConfigServices.Target(VpnText)!,
            new ServerOffer("1", "one", features), DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedVpnKeepsTheProxyPathEvenWhenABackupHasPriority(bool automatic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        await KeepVpnAsync(owner.Catalog(2, "one") with { Nodes = [node] }, entry).ConfigureAwait(false);
        var original = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var backup = original.Single(one => !one.Original);
        Assert.True(await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, backup.Id, 0, ct).ConfigureAwait(false));
        var catalog = TransportProxyCatalog.For(_store);
        var proxy = ProxyTransportModesTests.Http("GET", true);
        var first = await catalog.SaveLocalAsync(null, proxy, ct).ConfigureAwait(false);
        if (automatic)
        {
            var second = await catalog.SaveLocalAsync(null, proxy with { Host = "second.example.net" }, ct).ConfigureAwait(false);
            var plan = new ProxyFailoverPlan(true, true, [first, second], [], [first, second]);
            await catalog.ConfigureFailoverAsync("one", plan, ct).ConfigureAwait(false);
            Assert.Equal([first, second], await catalog.FailoverAsync("one", ct).ConfigureAwait(false));
        }
        else
        {
            await catalog.SelectAsync("one", first, ct).ConfigureAwait(false);
            Assert.Null(await catalog.FailoverAsync("one", ct).ConfigureAwait(false));
        }

        Assert.Equal(backup, (await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false))[0]);
        Assert.True(Assert.Single(await LinkedVpn.DialNodesAsync(_store, "one", VpnText, ct).ConfigureAwait(false)).Original);
        Assert.Null(await LinkedVpn.ExportAsync(_store, "one", VpnText, ct).ConfigureAwait(false));
        Assert.Null(await LinkedVpn.ResolveWithAsync(_store, "one", VpnText, backup.Id, ct,
            (_, _, _) => throw new InvalidOperationException("Unexpected direct request")).ConfigureAwait(false));

        await catalog.SelectAsync("one", first, ct, enabled: false).ConfigureAwait(false);
        Assert.Equal(backup, (await LinkedVpn.DialNodesAsync(_store, "one", VpnText, ct).ConfigureAwait(false))[0]);
        Assert.NotNull(await LinkedVpn.ExportAsync(_store, "one", VpnText, ct).ConfigureAwait(false));
        Assert.Null(await LinkedVpn.ResolveWithAsync(_store, "one", VpnText, backup.Id, ct, async (_, claim, token) =>
        {
            await catalog.SelectAsync("one", first, token).ConfigureAwait(false);
            return Transport(claim, ClientKey("newpsk"));
        }).ConfigureAwait(false));
    }

    [Fact]
    public async Task LateCatalogConfirmsTheDialedPeerRegardlessOfPriority()
    {
        var ct = TestContext.Current.CancellationToken;
        var before = LinkedVpn.List(null, VpnText);
        var source = Assert.Single(before);
        var accepted = new VpnPriorityEntry(source.Id, source.Host, source.Port);
        var transport = RunningTransportProxy.From(null, VpnText);
        var pending = LinkedVpn.ConfirmedNode(null, VpnText, transport, accepted);
        Assert.Null(pending);

        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        await KeepVpnAsync(nodes, entry).ConfigureAwait(false);
        var catalog = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var backup = Assert.Single(catalog, item => !item.Original);
        var moved = await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, backup.Id, 0, ct).ConfigureAwait(false);
        Assert.True(moved);
        var plan = await LinkedVpn.ExportAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.NotNull(plan);
        var after = LinkedVpn.List(plan, VpnText);
        Assert.Equal(backup, after[0]);

        var confirmed = LinkedVpn.ConfirmedNode(plan, VpnText, transport, accepted);
        Assert.Equal(accepted, confirmed);
        var noHandshake = LinkedVpn.ConfirmedNode(plan, VpnText, transport, null);
        Assert.Null(noHandshake);
        var changed = transport with { ServerKey = string.Empty };
        var otherPeer = LinkedVpn.ConfirmedNode(plan, VpnText, changed, accepted);
        Assert.Null(otherPeer);
        var otherAddress = transport with { TargetPort = backup.Port };
        var mismatch = LinkedVpn.ConfirmedNode(plan, VpnText, otherAddress, accepted);
        Assert.Null(mismatch);
        var proxy = new ProxyReference("local", "one");
        var proxied = transport with { Reference = proxy };
        var indirect = LinkedVpn.ConfirmedNode(plan, VpnText, proxied, accepted);
        Assert.Null(indirect);
        var invalid = plan with { Profiles = "{}" };
        var incomplete = LinkedVpn.ConfirmedNode(invalid, VpnText, transport, accepted);
        Assert.Null(incomplete);
        var selected = new VpnPriorityEntry(backup.Id, backup.Host, backup.Port);
        var alternate = new RunningTransportProxy(null, backup.Host, backup.Port, entry.Profile.ServerPublicKey);
        var running = LinkedVpn.ConfirmedNode(null, VpnText, alternate, selected);
        Assert.Equal(selected, running);
    }

    [Fact]
    public async Task DesktopLateCatalogConfirmsOnlyTheRunningOriginalTransport()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SaveConfigAsync("one", VpnText, ct).ConfigureAwait(false);
        var transport = RunningTransportProxy.From(null, VpnText);
        var before = await LinkedVpn.ConfirmOriginalAsync(_store, "one", transport, ct).ConfigureAwait(false);
        Assert.Null(before);

        using var owner = new Publisher();
        using var b = new Publisher();
        using var c = new Publisher();
        using var d = new Publisher();
        var second = Reserve(b);
        var third = Reserve(c, "third.example");
        var fourth = Reserve(d, "fourth.example");
        var nodes = owner.Catalog(2, "one") with { Nodes = [second.Node, third.Node, fourth.Node] };
        await KeepVpnAsync(nodes, second.Entry, third.Entry, fourth.Entry).ConfigureAwait(false);
        var catalog = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Equal(4, catalog.Length);
        var backup = catalog[2];
        var prioritized = await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, backup.Id, 0, ct).ConfigureAwait(false);
        Assert.True(prioritized);
        var accepted = await LinkedVpn.ConfirmOriginalAsync(_store, "one", transport, ct).ConfigureAwait(false);
        Assert.NotNull(accepted);
        Assert.Equal(LinkedVpn.Original, accepted.Id);
        Assert.Equal(transport.TargetHost, accepted.Host);
        Assert.Equal(transport.TargetPort, accepted.Port);

        var proxy = new ProxyReference("local", "one");
        var mismatches = new[]
        {
            transport with { TargetHost = backup.Host },
            transport with { TargetPort = backup.Port },
            transport with { ServerKey = third.Entry.Profile.ServerPublicKey },
            transport with { Reference = proxy },
        };
        foreach (var other in mismatches)
        {
            var rejected = await LinkedVpn.ConfirmOriginalAsync(_store, "one", other, ct).ConfigureAwait(false);
            Assert.Null(rejected);
        }

        var replacement = Publisher.Text("replacement");
        await _store.SaveConfigAsync("one", replacement, ct).ConfigureAwait(false);
        var changed = await LinkedVpn.ConfirmOriginalAsync(_store, "one", transport, ct).ConfigureAwait(false);
        Assert.Null(changed);
    }

    [Fact]
    public async Task DesktopIgnoresUnverifiedAndEmptyLateCatalogs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        var altered = entry.Profile with { Host = "wrong.example" };
        var invalid = entry with { Profile = altered };
        await KeepVpnAsync(nodes, invalid).ConfigureAwait(false);
        var transport = RunningTransportProxy.From(null, VpnText);
        var rejected = await LinkedVpn.ConfirmOriginalAsync(_store, "one", transport, ct).ConfigureAwait(false);
        Assert.Null(rejected);

        var empty = nodes with { Nodes = [], Revision = nodes.Revision + 1 };
        await KeepVpnAsync(empty).ConfigureAwait(false);
        var absent = await LinkedVpn.ConfirmOriginalAsync(_store, "one", transport, ct).ConfigureAwait(false);
        Assert.Null(absent);
    }

    [Fact]
    public async Task LinkedVpnPriorityFollowsNodeIdentityAcrossRestartAndCatalogChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var b = new Publisher();
        using var c = new Publisher();
        var first = Reserve(b);
        var second = Reserve(c, "second.example.net");
        var nodes = owner.Catalog(2, "one") with { Nodes = [first.Node, second.Node] };
        await KeepVpnAsync(nodes, first.Entry, second.Entry).ConfigureAwait(false);
        var initial = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Equal(3, initial.Length);
        Assert.True(initial[0].Original);
        Assert.True(await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, initial[2].Id, 0, ct).ConfigureAwait(false));
        Assert.False(await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, "unknown", 0, ct).ConfigureAwait(false));
        Assert.False(await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, initial[0].Id, 3, ct).ConfigureAwait(false));

        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        var plan = await LinkedVpn.ExportAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.NotNull(plan);
        Assert.Equal([initial[2], initial[0], initial[1]], LinkedVpn.List(plan, VpnText));
        Assert.True(Assert.Single(LinkedVpn.List(plan, Publisher.Text("another"))).Original);
        Assert.DoesNotContain(ClientKey("one"), JsonSerializer.Serialize(plan));
        Assert.DoesNotContain(ClientKey("newpsk"), JsonSerializer.Serialize(plan));
        var moved = Reserve(c, "moved.example.net");
        await KeepVpnAsync(nodes with { Revision = nodes.Revision + 1, Nodes = [moved.Node] }, moved.Entry).ConfigureAwait(false);
        var current = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Equal([initial[2] with { Host = moved.Node.Host }, initial[0]], current);
        await KeepVpnAsync(nodes, first.Entry, second.Entry).ConfigureAwait(false);
        Assert.Equal(current, await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false));
        await KeepVpnAsync(nodes with { Revision = nodes.Revision + 2, Nodes = [] }).ConfigureAwait(false);
        Assert.True(Assert.Single(await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false)).Original);
        Assert.Null(await LinkedVpn.ResolveAsync(_store, "one", VpnText, initial[2].Id, ct).ConfigureAwait(false));
        Assert.Equal(VpnText, await LinkedVpn.ResolveAsync(_store, "one", VpnText, initial[0].Id, ct).ConfigureAwait(false));
    }

    [Fact]
    public async Task LinkedVpnRequiresOneCatalogRevisionAndHonorsCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        await KeepVpnAsync(nodes, entry).ConfigureAwait(false);
        var plan = await LinkedVpn.ExportAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.NotNull(plan);
        var stale = JsonSerializer.Serialize(new VpnEntries(nodes.Revision - 1, [entry]), Wire);
        Assert.True(Assert.Single(LinkedVpn.List(plan with { Profiles = stale }, VpnText)).Original);
        var id = LinkedVpn.List(plan, VpnText)[1].Id;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinkedVpn.ResolveWithAsync(_store, "one", VpnText, id, source.Token, (_, claim, _) =>
            {
                source.Cancel();
                return Task.FromResult<JsonElement?>(Transport(claim, ClientKey("newpsk")));
            })).ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinkedVpn.ResolveAsync(plan, VpnText, id, source.Token)).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkedVpnBuildsOnlyTheSelectedProfileAndSealsTheClaim(bool hasPsk)
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var psk = hasPsk ? ClientKey("newpsk") : "";
        var (node, entry) = Reserve(remote, psk: psk);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        await KeepVpnAsync(nodes, entry).ConfigureAwait(false);
        var choices = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var result = await LinkedVpn.ResolveWithAsync(_store, "one", VpnText, choices[1].Id, ct, (point, claim, _) =>
        {
            Assert.Equal(entry.Profile.ServerPublicKey, point.ServerKey);
            Assert.Equal(node.Host, point.Host);
            Assert.Equal(node.Port, point.Port);
            Assert.Empty(point.Origin);
            Assert.Empty(point.TlsPin);
            Assert.Equal(nodes.Issuer, claim.GetProperty("issuer").GetGuid());
            Assert.Equal(entry.Profile.MemberId, claim.GetProperty("member").GetInt64());
            Assert.Equal(entry.Profile.Proof, claim.GetProperty("proof").Deserialize<SignedProfileData>(Wire));

            var proof = ServiceToken.Make(point.PrivateKey, point.ServerKey, 1);
            var body = ServiceToken.Hello(proof, point, claim);
            Assert.DoesNotContain("vpnTransport", body);
            Assert.DoesNotContain(point.PrivateKey, body);
            using var request = JsonDocument.Parse(body);
            var says = request.RootElement.GetProperty("says");
            var opened = ServiceToken.Open(ClientKey(node.Host), nodes.ClientKey, proof.Nonce,
                says.GetProperty("iv").GetString()!, says.GetProperty("data").GetString()!, ServiceToken.SaysContext);
            Assert.NotNull(opened);
            using var decrypted = JsonDocument.Parse(opened);
            Assert.True(JsonElement.DeepEquals(claim, decrypted.RootElement.GetProperty("vpnTransport")));
            return Task.FromResult<JsonElement?>(Transport(claim, psk));
        }).ConfigureAwait(false);
        Assert.NotNull(result);
        Assert.Contains("PrivateKey = " + ClientKey("one"), result);
        Assert.Contains("PublicKey = " + entry.Profile.ServerPublicKey, result);
        Assert.Contains("Endpoint = remote.example.net:54123", result);
        Assert.Contains("DNS = 10.10.0.1", result);
        Assert.Contains("Address = 10.10.0.4/32", result);
        Assert.Contains("Jc = 3", result);
        Assert.DoesNotContain("Jc = 6", result);
        Assert.DoesNotContain(ServerKey, result);
        Assert.DoesNotContain(ClientKey("psk-one"), result);
        Assert.Equal(hasPsk, result.Contains("PresharedKey", StringComparison.Ordinal));
        var persisted = await _store.GetSettingAsync(ServerOfferStore.Key("one"), ct).ConfigureAwait(false);
        Assert.DoesNotContain(ClientKey("newpsk"), persisted);
        Assert.DoesNotContain(ClientKey("one"), persisted);
    }

    private static JsonElement Transport(JsonElement claim, string psk, string field = "Jc", string value = "3") =>
        JsonSerializer.SerializeToElement(new
        {
            digest = claim.GetProperty("digest").GetString(),
            presharedKey = psk,
            obfuscation = new Dictionary<string, string> { [field] = value },
        }, Wire);

    [Fact]
    public async Task LinkedVpnRejectsStaleAndUnboundProfilesAndPreservesOriginal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        var revision = nodes.Revision;
        foreach (var invalid in new[]
        {
            Reserve(remote, revision: remote.Now.AddDays(-2).UtcTicks).Entry,
            Reserve(remote, revision: remote.Now.AddHours(2).UtcTicks).Entry,
            entry with { Profile = entry.Profile with { Proof = owner.Sign("forged") } },
            entry with { Profile = entry.Profile with { ServerPublicKey = ServerKey } },
            entry with { Profile = entry.Profile with { Dns = ["10.0.0.2"] } },
            entry with { Profile = entry.Profile with { ClientPublicKey = ClientKey("alien") } },
            entry with { Id = "123" },
        })
        {
            await KeepVpnAsync(nodes with { Revision = ++revision }, invalid).ConfigureAwait(false);
            Assert.True(Assert.Single(await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false)).Original);
        }

        await KeepVpnAsync(nodes with { Revision = ++revision }, entry, entry).ConfigureAwait(false);
        Assert.True(Assert.Single(await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false)).Original);
    }

    [Fact]
    public async Task LinkedVpnRejectsRevocationDuringDialAndUntrustedTransportFields()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var nodes = owner.Catalog(2, "one") with { Nodes = [node] };
        await KeepVpnAsync(nodes, entry).ConfigureAwait(false);
        var id = (await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false))[1].Id;
        Task<string?> Resolve(Func<JsonElement, JsonElement?> reply) => LinkedVpn.ResolveWithAsync(_store, "one", VpnText, id, ct,
            (_, claim, _) => Task.FromResult(reply(claim)));
        Assert.Null(await Resolve(_ => null).ConfigureAwait(false));
        Assert.Null(await Resolve(claim => Transport(claim, ClientKey("wrong"))).ConfigureAwait(false));
        Assert.Null(await Resolve(claim => Transport(claim, ClientKey("newpsk"), "PostUp", "command")).ConfigureAwait(false));
        Assert.Null(await Resolve(claim => Transport(claim, ClientKey("newpsk"), "I1", "ok\nPostUp=command")).ConfigureAwait(false));
        Assert.Null(await Resolve(claim => Transport(claim, ClientKey("newpsk"), "I1", "#ignore")).ConfigureAwait(false));
        Assert.Null(await LinkedVpn.ResolveWithAsync(_store, "one", VpnText, id, ct, async (_, claim, _) =>
        {
            await KeepVpnAsync(nodes with { Revision = nodes.Revision + 1, Nodes = [] }).ConfigureAwait(false);
            return Transport(claim, ClientKey("newpsk"));
        }).ConfigureAwait(false));
    }
}
