using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class TransportProxyCatalogTests : IAsyncLifetime
{
    private const string Source = "b4ca7082-c757-41cc-8094-1a3c0048375c";
    private static readonly DateTimeOffset Updated = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-proxy-catalog-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;
    private TransportProxyCatalog _catalog = null!;

    /// <inheritdoc/>
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync().ConfigureAwait(false);
        _catalog = new TransportProxyCatalog(_store);
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SnapshotMigratesTogetherAndReturnsThePersistedRevision()
    {
        await ConfigAsync("one", Key("server-one")).ConfigureAwait(false);
        await ConfigAsync("two", Key("server-two")).ConfigureAwait(false);
        var legacy = new ConfigTransport("one", true, WebSocketHost: "wss://relay.example.net/front", WebSocketPort: 9443);
        await _store.SetConfigTransportAsync(legacy).ConfigureAwait(false);
        var before = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);

        var snapshot = await _catalog.ReadSnapshotAsync().ConfigureAwait(false);
        Assert.Equal(before.Revision + 1, snapshot.State.Revision);
        var selection = Assert.Single(snapshot.State.Selections, entry => entry.Config == "one");
        Assert.NotNull(selection.Reference);
        Assert.Contains(snapshot.Summaries, proxy => proxy.Reference == selection.Reference);
        Assert.Single(snapshot.State.Selections, entry => entry.Config == "two");

        var persisted = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.Equal(persisted.ToPayload(), snapshot.State.ToPayload());
        var repeated = await _catalog.ReadSnapshotAsync().ConfigureAwait(false);
        Assert.Equal(snapshot.State.Revision, repeated.State.Revision);
        Assert.Equal(snapshot.State.ToPayload(), repeated.State.ToPayload());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnrelatedSettingsPreserveADisabledLegacySelection(bool advertised)
    {
        var target = await ConfigAsync("old", Key("server")).ConfigureAwait(false);
        var original = new ConfigTransport("old", true, WebSocketHost: "wss://account:password@relay.example.net/old", WebSocketPort: 9443);
        await _store.SetConfigTransportAsync(original).ConfigureAwait(false);
        if (advertised)
        {
            await ServerOfferStore.WriteAsync(_store, "old", target, LegacyOffer(8443, "offered"), Updated).ConfigureAwait(false);
        }
        var choice = await _catalog.SelectionAsync("old").ConfigureAwait(false);
        Assert.NotNull(choice.Reference);
        await _catalog.SelectAsync("old", choice.Reference, enabled: false).ConfigureAwait(false);
        var before = (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).ToPayload();
        var updated = original with { Mtu = 1380, UseRouting = false };
        await _store.SetConfigTransportAsync(updated).ConfigureAwait(false);

        await _catalog.LegacySettingsAsync("old", original, updated).ConfigureAwait(false);

        Assert.Equal(choice with { Enabled = false }, await _catalog.SelectionAsync("old").ConfigureAwait(false));
        Assert.Equal(before, (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).ToPayload());
        Assert.Null(await _catalog.ResolveAsync("old").ConfigureAwait(false));
    }

    [Fact]
    public async Task ServerCertificatePinFollowsHelloWithoutChangingTheSelectedProxy()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("vpn", Key("server")).ConfigureAwait(false);
        var proxy = Proxy("one");
        var reference = SignedReference(proxy.Id);

        await ApplyAsync(new string('A', 64)).ConfigureAwait(false);
        await _catalog.SelectAsync("vpn", reference).ConfigureAwait(false);
        foreach (var pin in new[] { new string('A', 64), new string('B', 64), "" })
        {
            await ApplyAsync(pin).ConfigureAwait(false);
            var summary = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
            Assert.Equal(pin, summary.Tls!.Pin);
            var selected = Assert.IsType<ResolvedTransportProxy>(await _catalog.ResolveAsync("vpn").ConfigureAwait(false));
            Assert.Equal(reference, selected.Record.Reference);
            Assert.Equal(pin, selected.Record.Proxy.Tls.Pin);
        }

        Task<bool> ApplyAsync(string pin) => _catalog.SynchronizeAsync("vpn", publisher,
            SignedOffer(key, publisher.ServerKey, [proxy with { Tls = proxy.Tls with { Pin = pin } }]), 51820);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedLegacySettingsStillRefreshTheMigratedFront(bool portOnly)
    {
        await ConfigAsync("old", Key("server")).ConfigureAwait(false);
        var original = new ConfigTransport("old", true, WebSocketHost: "wss://account:password@old.example.net/front", WebSocketPort: 9443);
        await _store.SetConfigTransportAsync(original).ConfigureAwait(false);
        var choice = await _catalog.SelectionAsync("old").ConfigureAwait(false);
        var updated = portOnly ? original with { WebSocketPort = 9554 }
            : original with { WebSocketHost = "wss://account:password@new.example.net/front" };
        await _store.SetConfigTransportAsync(updated).ConfigureAwait(false);

        await _catalog.LegacySettingsAsync("old", original, updated).ConfigureAwait(false);

        var resolved = await _catalog.ResolveAsync("old").ConfigureAwait(false);
        Assert.NotNull(resolved);
        Assert.Equal(choice.Reference, resolved.Record.Reference);
        Assert.Equal(portOnly ? "old.example.net" : "new.example.net", resolved.Record.Proxy.Host);
        Assert.Equal(portOnly ? 9554 : 9443, resolved.Record.Proxy.Port);
        Assert.Equal(new OfferedProxyAuth("legacy", "account:password"), resolved.Record.Proxy.Auth);
        Assert.True((await _catalog.SelectionAsync("old").ConfigureAwait(false)).Enabled);
    }

    [Fact]
    public async Task ManualLegacyMigrationPreservesTheChosenFrontAndCredentials()
    {
        var target = await ConfigAsync("manual", Key("server"), 51820).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("manual", true,
            WebSocketHost: "wss://account:password@relay.example.net:9443/old_path", WebSocketPort: 9443)).ConfigureAwait(false);

        var choice = await _catalog.SelectionAsync("manual").ConfigureAwait(false);
        var resolved = await _catalog.ResolveAsync("manual").ConfigureAwait(false);
        var revision = (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision;
        await _catalog.EnsureSelectionAsync("manual").ConfigureAwait(false);

        Assert.NotNull(choice.Reference);
        Assert.NotNull(resolved);
        Assert.True(resolved.Record.Local);
        Assert.True(resolved.Record.Legacy);
        Assert.False(resolved.Record.LegacyOffered);
        Assert.Equal("relay.example.net", resolved.Record.Proxy.Host);
        Assert.Equal(9443, resolved.Record.Proxy.Port);
        Assert.Equal("old_path", resolved.Record.Proxy.Path);
        Assert.Equal(new OfferedProxyAuth("legacy", "account:password"), resolved.Record.Proxy.Auth);
        Assert.Equal(target.Host, resolved.TargetHost);
        Assert.Equal(51820, resolved.TargetPort);
        Assert.Equal(choice, await _catalog.SelectionAsync("manual").ConfigureAwait(false));
        Assert.Equal(revision, (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision);
    }

    [Fact]
    public async Task AVerifiedLegacyHelloUpgradesAManualAliasWithoutChangingTheChoiceToDirect()
    {
        var target = await ConfigAsync("old", Key("server"), 51820).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("old", true,
            WebSocketHost: "wss://relay.example.net:9443/manual")).ConfigureAwait(false);
        var original = await _catalog.SelectionAsync("old").ConfigureAwait(false);

        await _catalog.SynchronizeAsync("old", target, LegacyOffer(8443, "offered"), 51820).ConfigureAwait(false);
        var choice = await _catalog.SelectionAsync("old").ConfigureAwait(false);
        var resolved = await _catalog.ResolveAsync("old").ConfigureAwait(false);

        Assert.NotNull(choice.Reference);
        Assert.NotEqual(original.Reference, choice.Reference);
        Assert.Equal(new ProxyReference(ProxySourceIdentity.Legacy(target.ServerKey), "legacy"), choice.Reference);
        Assert.NotNull(resolved);
        Assert.True(resolved.Record.LegacyOffered);
        Assert.Equal("offered", resolved.Record.Proxy.Path);
        Assert.Empty((await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Locals);
    }

    [Fact]
    public async Task AStoredLegacyOfferKeepsItsOriginalUdpDestinationRestriction()
    {
        var target = await ConfigAsync("old", Key("server"), 51820).ConfigureAwait(false);
        await ConfigAsync("other-port", target.ServerKey, 51821).ConfigureAwait(false);
        await ConfigAsync("other-server", Key("different-server"), 51820).ConfigureAwait(false);
        var text = await _store.GetConfigTextAsync("old").ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("old", true)).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "old", target, LegacyOffer(8443, "legacy"), Updated).ConfigureAwait(false);

        var choice = await _catalog.SelectionAsync("old").ConfigureAwait(false);
        var resolved = await _catalog.ResolveAsync("old").ConfigureAwait(false);
        Assert.NotNull(resolved);
        Assert.True(resolved.Record.LegacyOffered);
        Assert.Equal(51820, resolved.TargetPort);
        Assert.Equal(text, await _store.GetConfigTextAsync("old").ConfigureAwait(false));

        await FaultAsync("proxy-legacy-target", () => _catalog.SelectAsync("other-port", choice.Reference)).ConfigureAwait(false);
        await FaultAsync("proxy-legacy-target", () => _catalog.SelectAsync("other-server", choice.Reference)).ConfigureAwait(false);
        var state = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.True(await _store.TrySaveTransportProxyStateAsync(state with
        {
            Revision = state.Revision + 1,
            Selections = state.Selections.Where(one => one.Config is not ("other-port" or "other-server"))
                .Concat([new TransportProxySelection("other-port", choice.Reference),
                    new TransportProxySelection("other-server", choice.Reference)]).ToArray(),
        }, state.Revision).ConfigureAwait(false));
        await FaultAsync("proxy-legacy-target", () => _catalog.ResolveAsync("other-port")).ConfigureAwait(false);
        await FaultAsync("proxy-legacy-target", () => _catalog.ResolveAsync("other-server")).ConfigureAwait(false);
        Assert.Equal(choice.Reference, (await _catalog.SelectionAsync("other-port").ConfigureAwait(false)).Reference);
        Assert.Equal(choice.Reference, (await _catalog.SelectionAsync("other-server").ConfigureAwait(false)).Reference);
    }

    [Fact]
    public async Task AnUninitializedLegacySwitchSelectsThePublishedFrontWithoutUsingIt()
    {
        var target = await ConfigAsync("direct", Key("server")).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("direct", false)).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("direct", target, LegacyOffer(8443, "legacy"), 51820).ConfigureAwait(false);

        var choice = await _catalog.SelectionAsync("direct").ConfigureAwait(false);
        Assert.NotNull(choice.Reference);
        Assert.False(choice.Enabled);
        Assert.False(choice.UserChosen);
        Assert.Null(await _catalog.ResolveAsync("direct").ConfigureAwait(false));
        var plan = await _catalog.FailoverPlanAsync("direct").ConfigureAwait(false);
        Assert.Equal(choice.Reference, Assert.Single(plan.Order));
        Assert.Empty(plan.Disabled);
        Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
    }

    [Fact]
    public async Task ASelectedLegacyFrontMissingFromHelloDoesNotFallBackToUdp()
    {
        var target = await ConfigAsync("old", Key("server")).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("old", true)).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "old", target, new ServerOffer("1", "phone", new Dictionary<string, JsonElement>()), Updated).ConfigureAwait(false);

        Assert.NotNull((await _catalog.SelectionAsync("old").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("old")).ConfigureAwait(false);
    }

    [Fact]
    public async Task TwoSignedWgIssuersShareMetadataWithoutOverwritingTheirCredentials()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = await ConfigAsync("a", Key("server-a"), 51820).ConfigureAwait(false);
        var second = await ConfigAsync("b", Key("server-b"), 51821).ConfigureAwait(false);
        var consumer = await ConfigAsync("c", Key("server-c"), 51822).ConfigureAwait(false);
        var reference = SignedReference("one");
        await _catalog.SynchronizeAsync("a", first, SignedOffer(key, first.ServerKey, [Proxy("one", "credential-a")]), 51820).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("b", second, SignedOffer(key, second.ServerKey, [Proxy("one", "credential-b")]), 51821).ConfigureAwait(false);
        await _catalog.SelectAsync("a", reference).ConfigureAwait(false);
        await _catalog.SelectAsync("b", reference).ConfigureAwait(false);
        await _catalog.SelectAsync("c", reference).ConfigureAwait(false);

        Assert.Equal("credential-a", (await _catalog.ResolveAsync("a").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.Equal("credential-b", (await _catalog.ResolveAsync("b").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        var external = await _catalog.ResolveAsync("c").ConfigureAwait(false);
        Assert.NotNull(external);
        Assert.Equal("a", external.Publisher);
        Assert.Equal(consumer.Host, external.TargetHost);
        Assert.Equal(51822, external.TargetPort);
        Assert.Equal("cdn.example.net", external.Record.Proxy.Host);
        var summary = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
        Assert.Equal(reference, summary.Reference);
        Assert.Equal(new[] { first.Host, second.Host }, summary.Sources.OrderBy(one => one, StringComparer.Ordinal));
        var held = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.Single(held.Trust.Where(one => one.Kind == "signed"));
        Assert.Equal(new[] { "credential-a", "credential-b" }, held.Publications.Where(one => one.Slot == "catalog")
            .SelectMany(one => one.Records).Select(one => one.Proxy.Auth.Credential).OrderBy(one => one, StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheSameUnsignedUuidFromDifferentIssuersProducesDifferentEntries()
    {
        var first = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var second = await ConfigAsync("b", Key("server-b")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", first, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one", "credential-a")]))).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("b", second, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one", "credential-b")]))).ConfigureAwait(false);

        var entries = await _catalog.ListAsync().ConfigureAwait(false);
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, one => one.Reference == new ProxyReference(ProxySourceIdentity.Unsigned(Source, first.ServerKey), "one"));
        Assert.Contains(entries, one => one.Reference == new ProxyReference(ProxySourceIdentity.Unsigned(Source, second.ServerKey), "one"));
        Assert.Equal(2, entries.Select(one => one.Reference.Source).Distinct().Count());
    }

    [Fact]
    public async Task AVerifiedSignedUpgradeCarriesSelectionsToTheSignedNamespace()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-b")).ConfigureAwait(false);
        var oldReference = new ProxyReference(ProxySourceIdentity.Unsigned(Source, publisher.ServerKey), "one");
        await _catalog.SynchronizeAsync("a", publisher, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one")]))).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", oldReference).ConfigureAwait(false);

        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one")])).ConfigureAwait(false);

        Assert.Equal(SignedReference("one"), (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        Assert.Equal(SignedReference("one"), (await _catalog.ResolveAsync("consumer").ConfigureAwait(false))!.Record.Reference);
    }

    [Fact]
    public async Task AnotherPublishersSignedOfferDoesNotUpgradeAnUnsignedSelection()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var second = await ConfigAsync("b", Key("server-b")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-c")).ConfigureAwait(false);
        var original = new ProxyReference(ProxySourceIdentity.Unsigned(Source, first.ServerKey), "one");
        await _catalog.SynchronizeAsync("a", first, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one", "original")]))).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", original).ConfigureAwait(false);

        await _catalog.SynchronizeAsync("b", second, SignedOffer(key, second.ServerKey, [Proxy("one", "other")])).ConfigureAwait(false);

        Assert.Equal(original, (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        Assert.Equal("original", (await _catalog.ResolveAsync("consumer").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
    }

    [Fact]
    public async Task ReusingAConfigurationNameWithAnotherClientKeyDoesNotUpgradeItsOldUnsignedReference()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-b")).ConfigureAwait(false);
        var original = new ProxyReference(ProxySourceIdentity.Unsigned(Source, publisher.ServerKey), "one");
        await _catalog.SynchronizeAsync("a", publisher, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one")]))).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", original).ConfigureAwait(false);
        var text = (await _store.GetConfigTextAsync("a").ConfigureAwait(false))!
            .Replace(publisher.PrivateKey, Key("replacement-client"), StringComparison.Ordinal);
        await _store.SaveConfigAsync("a", text).ConfigureAwait(false);
        var changed = ConfigServices.Target(text)!;

        await _catalog.SynchronizeAsync("a", changed, SignedOffer(key, changed.ServerKey, [Proxy("one")])).ConfigureAwait(false);

        Assert.Equal(original, (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("consumer")).ConfigureAwait(false);
    }

    [Fact]
    public async Task AChangedPublisherIdentityCannotKeepServingItsStaleCredential()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-b")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one")])).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", SignedReference("one")).ConfigureAwait(false);
        var text = (await _store.GetConfigTextAsync("a").ConfigureAwait(false))!
            .Replace(publisher.ServerKey, Key("replacement-server"), StringComparison.Ordinal);

        await _store.SaveConfigAsync("a", text).ConfigureAwait(false);

        Assert.Equal(SignedReference("one"), (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("consumer")).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"version\":2,\"source\":\"b4ca7082-c757-41cc-8094-1a3c0048375c\",\"items\":[]}")]
    public async Task MalformedAndUnsupportedCatalogsRetainTheLastSnapshot(string payload)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one", "retained")])).ConfigureAwait(false);
        await _catalog.SelectAsync("a", SignedReference("one")).ConfigureAwait(false);
        var malformed = new ServerOffer("1", "phone", new Dictionary<string, JsonElement>
        {
            [ServerOffer.ProxiesFeature] = JsonSerializer.Deserialize<JsonElement>(payload),
        });

        await _catalog.SynchronizeAsync("a", publisher, malformed).ConfigureAwait(false);

        Assert.Equal("retained", (await _catalog.ResolveAsync("a").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.Equal("proxy-catalog-invalid", (await PublicationAsync("a").ConfigureAwait(false)).Error);
    }

    [Fact]
    public async Task AnInvalidSignatureDoesNotWithdrawOrReplaceThePreviousSnapshot()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var valid = SignedCatalog(key, Source, publisher.ServerKey, [Proxy("one", "retained")]);
        await _catalog.SynchronizeAsync("a", publisher, Offer(valid)).ConfigureAwait(false);
        await _catalog.SelectAsync("a", SignedReference("one")).ConfigureAwait(false);
        var invalid = valid with { Items = [], Proof = valid.Proof! with { Signature = Convert.ToBase64String(new byte[64]) } };

        await _catalog.SynchronizeAsync("a", publisher, Offer(invalid)).ConfigureAwait(false);

        Assert.Equal("retained", (await _catalog.ResolveAsync("a").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.Equal("proxy-catalog-invalid", (await PublicationAsync("a").ConfigureAwait(false)).Error);
    }

    [Fact]
    public async Task AProofCopiedFromAnotherWgIssuerDoesNotOverwriteTheReceivingPublication()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var second = await ConfigAsync("b", Key("server-b")).ConfigureAwait(false);
        var firstOffer = SignedOffer(key, first.ServerKey, [Proxy("one", "credential-a")]);
        await _catalog.SynchronizeAsync("a", first, firstOffer).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("b", second, SignedOffer(key, second.ServerKey, [Proxy("one", "credential-b")])).ConfigureAwait(false);
        await _catalog.SelectAsync("b", SignedReference("one")).ConfigureAwait(false);

        await _catalog.SynchronizeAsync("b", second, firstOffer).ConfigureAwait(false);

        Assert.Equal("credential-b", (await _catalog.ResolveAsync("b").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.Equal("proxy-source-invalid", (await PublicationAsync("b").ConfigureAwait(false)).Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnsignedOrAbsentCatalogCannotDowngradeAPinnedSource(bool absent)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one", "retained")])).ConfigureAwait(false);
        await _catalog.SelectAsync("a", SignedReference("one")).ConfigureAwait(false);
        var downgrade = absent ? LegacyOffer(8443, "legacy") : Offer(new OfferedProxyCatalog(1, Source, []));

        await _catalog.SynchronizeAsync("a", publisher, downgrade).ConfigureAwait(false);

        Assert.Equal("retained", (await _catalog.ResolveAsync("a").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.Equal("proxy-source-downgrade", (await PublicationAsync("a").ConfigureAwait(false)).Error);
        Assert.Equal(SignedReference("one"), (await _catalog.SelectionAsync("a").ConfigureAwait(false)).Reference);
    }

    [Fact]
    public async Task AConflictingSourceKeyCannotReplaceThePinnedKeyOrMetadata()
    {
        using var original = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var different = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(original, publisher.ServerKey, [Proxy("one", "retained")])).ConfigureAwait(false);
        await _catalog.SelectAsync("a", SignedReference("one")).ConfigureAwait(false);
        var changed = Proxy("one", "replacement") with { Host = "other.example.net", Updated = Updated.AddDays(1) };

        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(different, publisher.ServerKey, [changed])).ConfigureAwait(false);

        var resolved = await _catalog.ResolveAsync("a").ConfigureAwait(false);
        Assert.Equal("retained", resolved!.Record.Proxy.Auth.Credential);
        Assert.Equal("cdn.example.net", resolved.Record.Proxy.Host);
        Assert.Equal("proxy-source-conflict", (await PublicationAsync("a").ConfigureAwait(false)).Error);
        Assert.Equal(Convert.ToBase64String(original.ExportSubjectPublicKeyInfo()), Assert.Single(
            (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Trust.Where(one => one.Kind == "signed")).PublicKey);
    }

    [Fact]
    public async Task RenewingTheIdentitySignatureDoesNotAdvanceTheStoredRevision()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one")])).ConfigureAwait(false);
        var revision = (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision;

        Assert.False(await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one")])).ConfigureAwait(false));

        Assert.Equal(revision, (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Revision);
    }

    [Fact]
    public async Task WithdrawalsRetainTheSelectionUntilTheUserExplicitlyChoosesNone()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var first = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var second = await ConfigAsync("b", Key("server-b")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-c")).ConfigureAwait(false);
        var reference = SignedReference("one");
        await _catalog.SynchronizeAsync("a", first, SignedOffer(key, first.ServerKey, [Proxy("one", "credential-a")])).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("b", second, SignedOffer(key, second.ServerKey, [Proxy("one", "credential-b")])).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", reference).ConfigureAwait(false);

        await _catalog.SynchronizeAsync("a", first, SignedOffer(key, first.ServerKey, [])).ConfigureAwait(false);
        Assert.Equal("credential-b", (await _catalog.ResolveAsync("consumer").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
        Assert.False(Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Missing);

        await _catalog.SynchronizeAsync("b", second, SignedOffer(key, second.ServerKey, [])).ConfigureAwait(false);
        Assert.Equal(reference, (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("consumer")).ConfigureAwait(false);
        var missing = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
        Assert.True(missing.Missing);
        Assert.Equal("Proxy one", missing.Name);
        Assert.Equal(TransportProxyAvailability.Unavailable, missing.Availability);
        Assert.Single((await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Trust.Where(one => one.Kind == "signed"));

        using var differentKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await _catalog.SynchronizeAsync("a", first, SignedOffer(differentKey, first.ServerKey, [Proxy("one", "replacement")])).ConfigureAwait(false);
        Assert.Equal("proxy-source-conflict", (await PublicationAsync("a").ConfigureAwait(false)).Error);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("consumer")).ConfigureAwait(false);

        await _catalog.SelectAsync("consumer", null).ConfigureAwait(false);
        Assert.Null(await _catalog.ResolveAsync("consumer").ConfigureAwait(false));
    }

    [Fact]
    public async Task RemovingALocalEntryRetainsItsMissingReferenceAndOtherChoices()
    {
        await ConfigAsync("carried", Key("server-a")).ConfigureAwait(false);
        await ConfigAsync("direct", Key("server-b")).ConfigureAwait(false);
        var reference = await _catalog.SaveLocalAsync(null, Proxy("draft")).ConfigureAwait(false);
        await _catalog.SelectAsync("carried", reference).ConfigureAwait(false);
        await _catalog.SelectAsync("direct", null).ConfigureAwait(false);

        await _catalog.RemoveLocalAsync(reference).ConfigureAwait(false);

        Assert.Equal(reference, (await _catalog.SelectionAsync("carried").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("carried")).ConfigureAwait(false);
        Assert.Null(await _catalog.ResolveAsync("direct").ConfigureAwait(false));
        var missing = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
        Assert.True(missing.Local);
        Assert.True(missing.Missing);
    }

    [Fact]
    public async Task RenameAndDeletionFollowThePublicationWithoutRemovingSourceTrust()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        await ConfigAsync("consumer", Key("server-b")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", publisher, SignedOffer(key, publisher.ServerKey, [Proxy("one")])).ConfigureAwait(false);
        await _catalog.SelectAsync("a", SignedReference("one")).ConfigureAwait(false);
        await _catalog.SelectAsync("consumer", SignedReference("one")).ConfigureAwait(false);

        await _store.RenameConfigAsync("a", "renamed").ConfigureAwait(false);
        await _catalog.RenameAsync("a", "renamed").ConfigureAwait(false);
        Assert.Equal("renamed", (await _catalog.ResolveAsync("consumer").ConfigureAwait(false))!.Publisher);
        Assert.Equal(SignedReference("one"), (await _catalog.SelectionAsync("renamed").ConfigureAwait(false)).Reference);

        await _store.RemoveConfigAsync("renamed").ConfigureAwait(false);
        await _catalog.ForgetAsync("renamed").ConfigureAwait(false);
        var state = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.DoesNotContain(state.Publications, one => one.Publisher is "a" or "renamed");
        Assert.DoesNotContain(state.Selections, one => one.Config is "a" or "renamed");
        Assert.Single(state.Trust.Where(one => one.Kind == "signed"));
        Assert.Equal(SignedReference("one"), (await _catalog.SelectionAsync("consumer").ConfigureAwait(false)).Reference);
        await FaultAsync("proxy-missing", () => _catalog.ResolveAsync("consumer")).ConfigureAwait(false);
    }

    [Fact]
    public async Task SignedRawSourceCannotAliasTheLocalNamespace()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publisher = await ConfigAsync("a", Key("server-a")).ConfigureAwait(false);
        var local = await _catalog.SaveLocalAsync(null, Proxy("draft", "local-credential")).ConfigureAwait(false);
        await _catalog.SelectAsync("a", local).ConfigureAwait(false);
        var remote = new ProxyReference(ProxySourceIdentity.Signed(local.Source), local.Id);

        await _catalog.SynchronizeAsync("a", publisher,
            Offer(SignedCatalog(key, local.Source, publisher.ServerKey, [Proxy(local.Id, "remote-credential")]))).ConfigureAwait(false);

        var entries = await _catalog.ListAsync().ConfigureAwait(false);
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, one => one.Reference == local && one.Local);
        Assert.Contains(entries, one => one.Reference == remote && !one.Local);
        Assert.Equal("local-credential", (await _catalog.ResolveAsync("a").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
    }

    [Fact]
    public async Task AvailabilityStartsUnknownAndAnEditedDefinitionInvalidatesItsProbe()
    {
        var reference = await _catalog.SaveLocalAsync(null, Proxy("draft")).ConfigureAwait(false);
        Assert.Equal(TransportProxyAvailability.Unknown, Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Availability);
        await _catalog.ProbeAsync(reference, (_, _) => Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available))).ConfigureAwait(false);
        Assert.Equal(TransportProxyAvailability.Available, Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Availability);

        await _catalog.SaveLocalAsync(reference.Id, Proxy(reference.Id) with { Host = "changed.example.net" }).ConfigureAwait(false);

        Assert.Equal(TransportProxyAvailability.Unknown, Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Availability);
    }

    [Fact]
    public async Task AWithdrawnSourceSurvivesRestartInTheMissingSelection()
    {
        var target = await ConfigAsync("a", Key("issuer")).ConfigureAwait(false);
        var consumer = await ConfigAsync("b", Key("another-issuer")).ConfigureAwait(false);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await _catalog.SynchronizeAsync("a", target, SignedOffer(key, target.ServerKey, [Proxy("one")])).ConfigureAwait(false);
        await _catalog.SelectAsync("b", SignedReference("one")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", target, SignedOffer(key, target.ServerKey, [])).ConfigureAwait(false);

        var restarted = new TransportProxyCatalog(new SqliteStateStore(_path));
        var missing = Assert.Single(await restarted.ListAsync().ConfigureAwait(false));

        Assert.True(missing.Missing);
        Assert.Equal([target.Host], missing.Sources);
        Assert.DoesNotContain("credential", JsonSerializer.Serialize(missing, Web), StringComparison.Ordinal);
        Assert.NotEqual(target.ServerKey, consumer.ServerKey);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task AnEquivalentLegacyAliasIsShownOnlyWhileSelected(bool useLegacy, int expected)
    {
        var target = await ConfigAsync("a", Key("issuer")).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(new ConfigTransport("a", useLegacy)).ConfigureAwait(false);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var modern = SignedOffer(key, target.ServerKey, [Proxy("one") with { Host = target.Host, Port = 9443 }]);
        var features = modern.Features.ToDictionary(one => one.Key, one => one.Value);
        features[ServerOffer.WebSocketFeature] = JsonSerializer.SerializeToElement(new { port = 9443, path = "transport" }, Web);
        var offer = new ServerOffer("1", "phone", features);
        await ServerOfferStore.WriteAsync(_store, "a", target, offer, DateTimeOffset.UtcNow).ConfigureAwait(false);

        var records = await _catalog.ListAsync().ConfigureAwait(false);

        Assert.Equal(expected, records.Count);
        Assert.Contains(records, one => one.Reference == SignedReference("one"));
        var selection = await _catalog.SelectionAsync("a").ConfigureAwait(false);
        Assert.NotNull(selection.Reference);
    }

    [Fact]
    public async Task PublicAliasesFollowOnlyTheVerifiedUnsignedToSignedUpgrade()
    {
        var target = await ConfigAsync("a", Key("issuer")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", target, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one")]))).ConfigureAwait(false);
        var old = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Reference;
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await _catalog.SynchronizeAsync("a", target, SignedOffer(signer, target.ServerKey, [Proxy("one")])).ConfigureAwait(false);

        var upgraded = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false));
        Assert.Equal(SignedReference("one"), upgraded.Reference);
        Assert.Equal([old], upgraded.Aliases);
        Assert.DoesNotContain("credential", JsonSerializer.Serialize(upgraded, Web), StringComparison.OrdinalIgnoreCase);

        await _catalog.SynchronizeAsync("a", target, SignedOffer(signer, target.ServerKey, [])).ConfigureAwait(false);
        Assert.DoesNotContain(await _catalog.ListAsync().ConfigureAwait(false), one => one.Aliases?.Contains(old) == true);
    }

    [Fact]
    public async Task ForgedSourceAndChangedPublisherIdentityDoNotCreatePublicAliases()
    {
        var target = await ConfigAsync("a", Key("issuer")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("a", target, Offer(new OfferedProxyCatalog(1, Source, [Proxy("one")]))).ConfigureAwait(false);
        var old = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Reference;
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await _catalog.SynchronizeAsync("a", target, SignedOffer(signer, Key("wrong-issuer"), [Proxy("one")])).ConfigureAwait(false);
        Assert.DoesNotContain(await _catalog.ListAsync().ConfigureAwait(false), one => one.Aliases?.Contains(old) == true);
        await _catalog.SynchronizeAsync("a", target, SignedOffer(signer, target.ServerKey, [Proxy("one")])).ConfigureAwait(false);
        await ConfigAsync("a", Key("replacement-issuer")).ConfigureAwait(false);
        Assert.DoesNotContain(await _catalog.ListAsync().ConfigureAwait(false), one => one.Aliases?.Contains(old) == true);
    }

    [Fact]
    public async Task OnlyASignedProtocolProofUpgradesAnUnversionedGetRecord()
    {
        var legacy = Proxy("get") with
        {
            Transport = "xhttp", Auth = new OfferedProxyAuth("vless", "22222222-2222-2222-2222-222222222222"),
            Xhttp = new OfferedXHttp("packet-up", "GET", "header", Scheme: "https"),
        };
        var reference = await _catalog.SaveLocalAsync(null, legacy).ConfigureAwait(false);
        await _catalog.ProbeAsync(reference, (_, _) => Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available))).ConfigureAwait(false);
        Assert.Equal("xhttp", (await _catalog.LocalAsync(reference).ConfigureAwait(false))!.Proxy.Transport);
        await _catalog.ProbeAsync(reference, (_, _) => Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: 2))).ConfigureAwait(false);
        var after = (await _catalog.LocalAsync(reference).ConfigureAwait(false))!;
        Assert.Equal(reference, after.Reference);
        Assert.Equal("http", after.Proxy.Transport);
        Assert.Equal(legacy.Auth.Credential, after.Proxy.Auth.Credential);
        Assert.True(after.Proxy.Tls.Enabled);
        await _catalog.SaveLocalAsync(reference.Id, legacy with { Name = "Renamed" }).ConfigureAwait(false);
        Assert.Equal("http", (await _catalog.LocalAsync(reference).ConfigureAwait(false))!.Proxy.Transport);
    }

    [Fact]
    public async Task ModernHelloPreservesSelectionAndDestinationRestrictions()
    {
        var target = await ConfigAsync("modern", Key("issuer")).ConfigureAwait(false);
        var item = ProxyTransportModesTests.Http("POST", true) with
        {
            Targets = new ProxyTargets(true, [new ProxyDestination(target.Host, 51820)]),
        };
        var feature = new OfferedProxyCatalog(2, Source, [item]);
        var offer = new ServerOffer("new", "phone", new Dictionary<string, JsonElement>
        {
            [ServerOffer.ProxiesV2Feature] = JsonSerializer.SerializeToElement(feature, Web),
        });
        await _catalog.SynchronizeAsync("modern", target, offer).ConfigureAwait(false);
        var reference = Assert.Single(await _catalog.ListAsync().ConfigureAwait(false)).Reference;
        await _catalog.SelectAsync("modern", reference).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("modern", target, offer).ConfigureAwait(false);
        var selected = (await _catalog.ResolveAsync("modern").ConfigureAwait(false))!;
        Assert.Equal(reference, selected.Record.Reference);
        Assert.Equal("POST", selected.Record.Proxy.Http!.Method);
        Assert.True(selected.Record.Proxy.Tls.Enabled);
        Assert.Equal(target.Host, selected.TargetHost);
        Assert.Equal(51820, selected.TargetPort);
        Assert.True(selected.Record.Proxy.Targets!.Restricted);
        Assert.Equal(reference, (await _catalog.SelectionAsync("modern").ConfigureAwait(false)).Reference);
    }

    [Fact]
    public async Task ExplicitLegacyTlsTrustKeepsTheCachedPublisherAndSelection()
    {
        var target = await ConfigAsync("legacy-trust", Key("issuer")).ConfigureAwait(false);
        var text = (await _store.GetConfigTextAsync("legacy-trust").ConfigureAwait(false))!;
        await _store.SetConfigTransportAsync(new ConfigTransport("legacy-trust", true)).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "legacy-trust", target, LegacyOffer(9443, "legacy"), DateTimeOffset.UtcNow).ConfigureAwait(false);
        await _catalog.EnsureSelectionAsync("legacy-trust").ConfigureAwait(false);
        var before = (await _catalog.ResolveAsync("legacy-trust").ConfigureAwait(false))!;
        var pin = new string('a', 64);
        var changed = text + "\n# AmneziaGeo Services TLS Name = tls.example.net\n# AmneziaGeo Services TLS Pin = " + pin + "\n";
        await _store.SaveConfigAsync("legacy-trust", changed).ConfigureAwait(false);
        Assert.Equal(target.Mark(), ConfigServices.Target(changed)!.Mark());
        var after = (await _catalog.ResolveAsync("legacy-trust").ConfigureAwait(false))!;
        Assert.Equal(before.Record.Reference, after.Record.Reference);
        Assert.Equal(before.Record.Proxy.Auth, after.Record.Proxy.Auth);
        Assert.Equal("tls.example.net", after.Record.Proxy.Tls.ServerName);
        Assert.Equal(pin, after.Record.Proxy.Tls.Pin);
        Assert.Equal(9443, (await ServerOfferStore.ReadAsync(_store, "legacy-trust", changed).ConfigureAwait(false)).WebSocketPort);
    }

    [Theory]
    [InlineData("http")]
    [InlineData("quic")]
    public async Task UnsupportedRuntimeKeepsTheRecordAndSelectionWithoutDialing(string transport)
    {
        await ConfigAsync("limited", Key("issuer")).ConfigureAwait(false);
        var proxy = transport == "http" ? ProxyTransportModesTests.Http("POST", true)
            : Proxy("quic") with { Transport = "quic", Quic = new OfferedProxyQuic(1, "webtransport", "framed-stream") };
        var full = new TransportProxyCatalog(_store, fullRuntime: true);
        var reference = await full.SaveLocalAsync(null, proxy).ConfigureAwait(false);
        await full.SelectAsync("limited", reference).ConfigureAwait(false);
        var before = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        var limited = new TransportProxyCatalog(_store, fullRuntime: false);
        var selection = await Assert.ThrowsAsync<TransportProxyFault>(() => limited.SelectAsync("limited", reference)).ConfigureAwait(false);
        var resolution = await Assert.ThrowsAsync<TransportProxyFault>(() => limited.ResolveAsync("limited")).ConfigureAwait(false);
        Assert.Equal("proxy-platform-unsupported", selection.Code);
        Assert.Equal(selection.Code, resolution.Code);
        var calls = 0;
        var result = await limited.ProbeAsync(reference, (_, _) =>
        {
            calls++;
            return Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available));
        }).ConfigureAwait(false);
        Assert.Equal(0, calls);
        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        Assert.Equal(selection.Code, result.Fault);
        var summary = Assert.Single(await limited.ListAsync().ConfigureAwait(false));
        Assert.Equal(selection.Code, summary.Fault);
        Assert.Empty(summary.CompatibleConfigs!);
        var after = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.Equal(before.Locals, after.Locals);
        Assert.Equal(before.Selections, after.Selections);
    }

    [Fact]
    public async Task AnUnchosenConfigurationSelectsItsOwnPublishedProxyWithoutUsingIt()
    {
        var target = await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        var initial = await _catalog.SelectionAsync("fresh").ConfigureAwait(false);
        Assert.Null(initial.Reference);
        Assert.False(initial.UserChosen);
        await _catalog.SynchronizeAsync("fresh", target, Offer(new OfferedProxyCatalog(1, Source, [Proxy("own")])), 51820).ConfigureAwait(false);
        var selected = await _catalog.SelectionAsync("fresh").ConfigureAwait(false);
        Assert.Equal("own", selected.Reference!.Id);
        Assert.False(selected.Enabled);
        Assert.False(selected.UserChosen);
        Assert.Null(await _catalog.ResolveAsync("fresh").ConfigureAwait(false));
        var plan = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);
        Assert.Equal(selected.Reference, Assert.Single(plan.Order));
        Assert.Empty(plan.Disabled);
    }

    [Fact]
    public async Task AConfigurationBootstrapsFailoverWithoutHelloAndPreservesLocalOrder()
    {
        var target = await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        var config = (await _store.GetConfigTextAsync("fresh").ConfigureAwait(false))!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var offered = SignedCatalog(key, Source, target.ServerKey, [Proxy("z-first"), Proxy("a-second")]) with
        {
            Version = 2, Automatic = true,
        };
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(offered, Web));
        await _store.SaveConfigAsync("fresh", $"# AmneziaGeo Proxy List = {payload}\n{config}").ConfigureAwait(false);
        var first = SignedReference("z-first");
        var second = SignedReference("a-second");
        var initial = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);
        Assert.Equal([first, second], initial.Order);
        Assert.Empty(initial.Disabled);
        Assert.False(initial.Enabled);
        Assert.Null(await _catalog.FailoverAsync("fresh").ConfigureAwait(false));
        Assert.Null(await _catalog.ResolveAsync("fresh").ConfigureAwait(false));

        await _catalog.ConfigureFailoverAsync("fresh", initial with { Enabled = true }).ConfigureAwait(false);
        Assert.Equal([first, second], await _catalog.FailoverAsync("fresh").ConfigureAwait(false));
        Assert.Equal(first, (await _catalog.ResolveAsync("fresh").ConfigureAwait(false))!.Record.Reference);

        await _catalog.ConfigureFailoverAsync("fresh", initial with
        {
            Enabled = true, Order = [second, first], Disabled = [first],
        }).ConfigureAwait(false);
        var newProxy = SignedReference("b-new");
        var refresh = offered with { Items = [Proxy("b-new"), Proxy("z-first"), Proxy("a-second")] };
        var hello = new ServerOffer("1", "phone", new Dictionary<string, JsonElement>
        {
            [ServerOffer.ProxiesV2Feature] = JsonSerializer.SerializeToElement(refresh, Web),
        });
        await _catalog.SynchronizeAsync("fresh", target, hello, 51820).ConfigureAwait(false);

        var reopened = new TransportProxyCatalog(_store);
        Assert.Equal([second, newProxy], await reopened.FailoverAsync("fresh").ConfigureAwait(false));
        Assert.Equal(second, (await reopened.ResolveAsync("fresh").ConfigureAwait(false))!.Record.Reference);
        await reopened.SelectAsync("fresh", null, enabled: false).ConfigureAwait(false);
        Assert.Null(await reopened.FailoverAsync("fresh").ConfigureAwait(false));
        Assert.Null(await reopened.ResolveAsync("fresh").ConfigureAwait(false));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task ALinkedQuicProxyResolvesFromTheServerCatalogAndWithdrawsWithoutChangingLocalPriority(
        bool fromConfig,
        bool anonymous)
    {
        const string configName = "office";
        const string linkedId = "linked-dac68dba02bc4021a028a7cf9703eee9-remote";
        const int endpointPort = 443;
        var issuer = Key("server");
        var target = await ConfigAsync(configName, issuer, endpointPort).ConfigureAwait(false);
        var config = (await _store.GetConfigTextAsync(configName).ConfigureAwait(false))!;
        var destination = new ProxyDestination(target.Host, endpointPort);
        var allowed = new[] { destination };
        var destinations = new ProxyTargets(true, allowed);
        var pin = new string('A', 64);
        var certificate = new OfferedProxyTls("quic.example.net", pin);
        var credential = anonymous ? "" : "328620a7-3086-4f5c-b3fc-8dcbc7ee2009";
        var auth = new OfferedProxyAuth("bearer", credential);
        var framing = new OfferedProxyQuic(1, "webtransport", "framed-stream");
        var linked = new OfferedProxy(linkedId, "Linked QUIC", "quic", "quic.example.net", 8443, "linked-path",
            certificate, auth, Updated, Targets: destinations, Quic: framing, Scope: "selected", Anonymous: anonymous);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var linkedItems = new[] { linked };
        var signed = SignedCatalog(key, Source, target.ServerKey, linkedItems);
        var published = signed with { Version = 2, Automatic = true };
        var reference = SignedReference(linkedId);

        if (fromConfig)
        {
            var payload = JsonSerializer.SerializeToUtf8Bytes(published, Web);
            var encoded = Convert.ToBase64String(payload);
            var receivedConfig = $"# AmneziaGeo Proxy List = {encoded}\n{config}";
            await _store.SaveConfigAsync(configName, receivedConfig).ConfigureAwait(false);
        }
        else
        {
            var hello = ModernOffer(published);
            await _catalog.SynchronizeAsync(configName, target, hello, endpointPort).ConfigureAwait(false);
        }

        var initial = await _catalog.ResolveAsync(configName).ConfigureAwait(false);
        Assert.Null(initial);
        var advertisedProxies = await _catalog.ListAsync().ConfigureAwait(false);
        var advertised = Assert.Single(advertisedProxies);
        Assert.False(advertised.Local);
        var compatible = Assert.Single(advertised.CompatibleConfigs!);
        Assert.Equal(configName, compatible);
        var requiresToken = !anonymous;
        Assert.Equal(requiresToken, advertised.HasToken);
        await _catalog.SelectAsync(configName, reference).ConfigureAwait(false);
        var resolved = await _catalog.ResolveAsync(configName).ConfigureAwait(false);
        Assert.NotNull(resolved);
        Assert.Equal(reference, resolved.Record.Reference);
        Assert.Equal(linked.Path, resolved.Record.Proxy.Path);
        Assert.Equal(certificate, resolved.Record.Proxy.Tls);
        Assert.Equal(auth, resolved.Record.Proxy.Auth);
        Assert.Equal(framing, resolved.Record.Proxy.Quic);
        Assert.Equal(target.Host, resolved.TargetHost);
        Assert.Equal(endpointPort, resolved.TargetPort);

        var wrongPort = config.Replace("example.net:443", "example.net:444", StringComparison.Ordinal);
        var wrongHost = config.Replace(target.Host, "another.example.net", StringComparison.Ordinal);
        await FaultAsync("proxy-target-denied", () => _catalog.ResolveRunningAsync(configName, wrongPort, reference)).ConfigureAwait(false);
        await FaultAsync("proxy-target-denied", () => _catalog.ResolveRunningAsync(configName, wrongHost, reference)).ConfigureAwait(false);

        var firstProxy = Proxy("local-first");
        var secondProxy = Proxy("local-second");
        var first = await _catalog.SaveLocalAsync(null, firstProxy, ownerConfig: configName).ConfigureAwait(false);
        var second = await _catalog.SaveLocalAsync(null, secondProxy, ownerConfig: configName).ConfigureAwait(false);
        var preferredOrder = new[] { second, first, reference };
        var disabled = Array.Empty<ProxyReference>();
        var local = new[] { first, second };
        var preferred = new ProxyFailoverPlan(true, true, preferredOrder, disabled, local);
        await _catalog.ConfigureFailoverAsync(configName, preferred).ConfigureAwait(false);

        var emptyCatalog = published with { Items = [], Automatic = false };
        var withdrawn = ModernOffer(emptyCatalog);
        await _catalog.SynchronizeAsync(configName, target, withdrawn, endpointPort).ConfigureAwait(false);
        var reopened = new TransportProxyCatalog(_store);
        var choice = await reopened.FailoverPlanAsync(configName).ConfigureAwait(false);
        var expectedOrder = new[] { second, first };
        Assert.Equal(expectedOrder, choice.Order);
        Assert.True(choice.Enabled);
        var current = await reopened.ResolveAsync(configName).ConfigureAwait(false);
        Assert.Equal(second, current?.Record.Reference);
        var remaining = await reopened.ListAsync().ConfigureAwait(false);
        Assert.DoesNotContain(remaining, item => item.Reference == reference);

        static ServerOffer ModernOffer(OfferedProxyCatalog catalog)
        {
            var body = JsonSerializer.SerializeToElement(catalog, Web);
            var features = new Dictionary<string, JsonElement> { [ServerOffer.ProxiesV2Feature] = body };
            return new ServerOffer("1", "phone", features);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnOldSingleProxyChoiceProjectsItsSelectionRegardlessOfUsage(bool enabled)
    {
        await ConfigAsync("old", Key("server")).ConfigureAwait(false);
        var first = await _catalog.SaveLocalAsync(null, Proxy("first"), ownerConfig: "old").ConfigureAwait(false);
        var second = await _catalog.SaveLocalAsync(null, Proxy("second"), ownerConfig: "old").ConfigureAwait(false);
        await _catalog.ConfigureFailoverAsync("old", new ProxyFailoverPlan(true, true,
            [first, second], [second], [first, second])).ConfigureAwait(false);
        await _catalog.SelectAsync("old", second, enabled: enabled).ConfigureAwait(false);

        var plan = await _catalog.FailoverPlanAsync("old").ConfigureAwait(false);

        Assert.Equal([first, second], plan.Order);
        Assert.Equal(first, Assert.Single(plan.Disabled));
        Assert.Equal(enabled, plan.Enabled);
        Assert.Null(await _catalog.FailoverAsync("old").ConfigureAwait(false));
        Assert.Equal(enabled ? second : null, (await _catalog.ResolveAsync("old").ConfigureAwait(false))?.Record.Reference);
    }

    [Fact]
    public async Task EditingTheProxyListUsesItsCheckedOrderAndReturnsToDirectWhenCleared()
    {
        await ConfigAsync("office", Key("server")).ConfigureAwait(false);
        var first = await _catalog.SaveLocalAsync(null, Proxy("first"), ownerConfig: "office").ConfigureAwait(false);
        var second = await _catalog.SaveLocalAsync(null, Proxy("second"), ownerConfig: "office").ConfigureAwait(false);
        await _catalog.SelectAsync("office", first).ConfigureAwait(false);

        var old = await _catalog.FailoverPlanAsync("office").ConfigureAwait(false);
        Assert.Equal(first, Assert.Single(old.Order));
        Assert.Equal(first, Assert.Single(old.Manual));
        Assert.Empty(old.Disabled);

        await _catalog.ConfigureFailoverAsync("office", old with
        {
            Enabled = false, Order = [second, first], Manual = [first, second],
        }).ConfigureAwait(false);
        var reopened = new TransportProxyCatalog(_store);
        var paused = await reopened.FailoverPlanAsync("office").ConfigureAwait(false);
        Assert.Equal([second, first], paused.Order);
        Assert.Empty(paused.Disabled);
        Assert.False(paused.Enabled);
        Assert.Null(await reopened.FailoverAsync("office").ConfigureAwait(false));
        Assert.Null(await reopened.ResolveAsync("office").ConfigureAwait(false));

        await reopened.ConfigureFailoverAsync("office", paused with { Enabled = true }).ConfigureAwait(false);
        Assert.Equal([second, first], await reopened.FailoverAsync("office").ConfigureAwait(false));
        Assert.Equal(second, (await reopened.ResolveAsync("office").ConfigureAwait(false))?.Record.Reference);

        await _catalog.RemoveLocalAsync(second).ConfigureAwait(false);
        Assert.Equal([second, first], await reopened.FailoverAsync("office").ConfigureAwait(false));
        Assert.Equal(first, (await reopened.ResolveAsync("office").ConfigureAwait(false))?.Record.Reference);

        var saved = await reopened.FailoverPlanAsync("office").ConfigureAwait(false);
        await reopened.ConfigureFailoverAsync("office", saved with { Disabled = [first, second] }).ConfigureAwait(false);

        Assert.Null(await reopened.FailoverAsync("office").ConfigureAwait(false));
        Assert.Null(await reopened.ResolveAsync("office").ConfigureAwait(false));
        Assert.False((await reopened.FailoverPlanAsync("office").ConfigureAwait(false)).Enabled);
    }

    [Fact]
    public async Task PausedSavedPlanRetainsItsCheckedCandidates()
    {
        await ConfigAsync("office", Key("server")).ConfigureAwait(false);
        var first = await _catalog.SaveLocalAsync(null, Proxy("first"), ownerConfig: "office").ConfigureAwait(false);
        var second = await _catalog.SaveLocalAsync(null, Proxy("second"), ownerConfig: "office").ConfigureAwait(false);
        await _catalog.ConfigureFailoverAsync("office", new ProxyFailoverPlan(true, true,
            [first, second], [second], [first, second])).ConfigureAwait(false);

        var original = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        Assert.True(await _store.TrySaveTransportProxyStateAsync(original with
        {
            Revision = original.Revision + 1,
            Selections = [Assert.Single(original.Selections) with { Enabled = false }],
        }, original.Revision).ConfigureAwait(false));

        var plan = await _catalog.FailoverPlanAsync("office").ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Equal([first, second], plan.Order);
        Assert.Equal(second, Assert.Single(plan.Disabled));
        Assert.Null(await _catalog.ResolveAsync("office").ConfigureAwait(false));
    }

    [Fact]
    public async Task AWithdrawnSelectionDoesNotSilentlyEnableDirect()
    {
        var target = await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        var config = (await _store.GetConfigTextAsync("fresh").ConfigureAwait(false))!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var offered = SignedCatalog(key, Source, target.ServerKey, [Proxy("published")]) with { Version = 2, Automatic = true };
        var embedded = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(offered, Web));
        await _store.SaveConfigAsync("fresh", $"# AmneziaGeo Proxy List = {embedded}\n{config}").ConfigureAwait(false);
        var published = SignedReference("published");
        var initial = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);
        await _catalog.ConfigureFailoverAsync("fresh", initial with { Enabled = true }).ConfigureAwait(false);
        Assert.Equal(published, Assert.Single((await _catalog.FailoverAsync("fresh").ConfigureAwait(false))!));
        var stale = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);

        await _store.SaveConfigAsync("fresh", config).ConfigureAwait(false);

        var rejected = await Assert.ThrowsAsync<TransportProxyFault>(() =>
            _catalog.ConfigureFailoverAsync("fresh", stale with { Manual = [published] })).ConfigureAwait(false);
        Assert.Equal("proxy-missing", rejected.Code);
        await _catalog.ConfigureFailoverAsync("fresh", stale).ConfigureAwait(false);

        Assert.Empty((await _catalog.FailoverAsync("fresh").ConfigureAwait(false))!);
        var error = await Assert.ThrowsAsync<TransportProxyFault>(() => _catalog.ResolveAsync("fresh")).ConfigureAwait(false);
        Assert.Equal("proxy-missing", error.Code);

        var saved = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);
        Assert.Equal(published, Assert.Single(saved.Order));
        Assert.Empty(saved.Disabled);
        await _catalog.ConfigureFailoverAsync("fresh", saved with { Disabled = [published] }).ConfigureAwait(false);

        Assert.Null(await _catalog.FailoverAsync("fresh").ConfigureAwait(false));
        Assert.Null(await _catalog.ResolveAsync("fresh").ConfigureAwait(false));
    }

    [Fact]
    public async Task ASubscriptionResetWithdrawsPublishedCandidatesAndKeepsTheManualQueue()
    {
        var target = await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        var config = (await _store.GetConfigTextAsync("fresh").ConfigureAwait(false))!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var published = SignedReference("published");
        var offer = SignedCatalog(key, Source, target.ServerKey, [Proxy("published")]) with { Version = 2, Automatic = true };
        await _store.SaveConfigAsync("fresh", WithList(offer)).ConfigureAwait(false);
        var initial = await _catalog.FailoverPlanAsync("fresh").ConfigureAwait(false);
        Assert.False(initial.Enabled);
        Assert.Equal(published, Assert.Single(initial.Order));
        Assert.Empty(initial.Disabled);
        var manual = await _catalog.SaveLocalAsync(null, Proxy("manual"), ownerConfig: "fresh").ConfigureAwait(false);
        await _catalog.ConfigureFailoverAsync("fresh", new ProxyFailoverPlan(true, true, [published, manual], [], [manual])).ConfigureAwait(false);

        await _store.SaveConfigAsync("fresh", config).ConfigureAwait(false);
        await _catalog.EnsureSelectionAsync("fresh").ConfigureAwait(false);
        var reopened = new TransportProxyCatalog(_store);
        Assert.Equal([manual], await reopened.FailoverAsync("fresh").ConfigureAwait(false));

        string WithList(OfferedProxyCatalog catalog) =>
            $"# AmneziaGeo Proxy List = {Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(catalog, Web))}\n{config}";
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APortableBundleRetainsTheManualCandidatesTheirOrderAndUsage(bool enabled)
    {
        var issuer = Key("server");
        await ConfigAsync("office", issuer).ConfigureAwait(false);
        var first = await _catalog.SaveLocalAsync(null, Proxy("first", "test-token-one"), ownerConfig: "office").ConfigureAwait(false);
        var second = await _catalog.SaveLocalAsync(null, Proxy("second", "test-token-two"), ownerConfig: "office").ConfigureAwait(false);
        await _catalog.ConfigureFailoverAsync("office", new ProxyFailoverPlan(true, enabled,
            [second, first], [first], [first, second])).ConfigureAwait(false);
        var exported = await TransportProxyPortability.ExportAsync(_store, "office").ConfigureAwait(false);

        await ConfigAsync("restored", issuer).ConfigureAwait(false);
        await TransportProxyPortability.ApplyAsync(_store, "restored", exported).ConfigureAwait(false);
        var restored = await _catalog.FailoverPlanAsync("restored").ConfigureAwait(false);
        Assert.True(restored.Automatic);
        Assert.Equal(2, restored.Order.Count);
        Assert.Equal(restored.Order[1], Assert.Single(restored.Disabled));
        Assert.Equal(enabled, restored.Enabled);
        if (!enabled)
        {
            Assert.Null(await _catalog.ResolveAsync("restored").ConfigureAwait(false));
            await _catalog.ConfigureFailoverAsync("restored", restored with { Enabled = true }).ConfigureAwait(false);
        }
        Assert.Equal(restored.Order[0], Assert.Single((await _catalog.FailoverAsync("restored").ConfigureAwait(false))!));
        Assert.Equal("test-token-two", (await _catalog.ResolveAsync("restored").ConfigureAwait(false))!.Record.Proxy.Auth.Credential);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitDisableSurvivesHelloAndCatalogueReload(bool clearReference)
    {
        var target = await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        await _catalog.EnsureSelectionAsync("fresh").ConfigureAwait(false);
        var offer = Offer(new OfferedProxyCatalog(1, Source, [Proxy("own")]));
        await _catalog.SynchronizeAsync("fresh", target, offer, 51820).ConfigureAwait(false);
        var reference = (await _catalog.SelectionAsync("fresh").ConfigureAwait(false)).Reference;
        await _catalog.SelectAsync("fresh", clearReference ? null : reference, enabled: false).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("fresh", target, offer, 51820).ConfigureAwait(false);
        var reopened = new TransportProxyCatalog(_store);
        var selected = await reopened.SelectionAsync("fresh").ConfigureAwait(false);
        Assert.True(selected.UserChosen);
        Assert.False(selected.Enabled);
        Assert.Equal(clearReference ? null : reference, selected.Reference);
    }

    [Fact]
    public async Task AnotherPublishersProxyDoesNotBecomeADefault()
    {
        var target = await ConfigAsync("other", Key("server")).ConfigureAwait(false);
        await ConfigAsync("fresh", Key("server")).ConfigureAwait(false);
        await _catalog.SynchronizeAsync("other", target, Offer(new OfferedProxyCatalog(1, Source, [Proxy("foreign")])), 51820).ConfigureAwait(false);
        Assert.Null((await _catalog.SelectionAsync("fresh").ConfigureAwait(false)).Reference);
    }

    [Fact]
    public void AnOldEmptySelectionCanReceiveTheProviderDefault()
    {
        var state = TransportProxyState.Parse("{\"version\":2,\"selections\":[{\"config\":\"vpn\",\"reference\":null,\"enabled\":false}]}");
        var decision = Assert.Single(state.Selections);
        Assert.False(decision.UserChosen);
        Assert.False(decision.Enabled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnOldEmptySelectionTakesTheProviderProxyAfterReload(bool enabled)
    {
        var target = await ConfigAsync("old", Key("issuer")).ConfigureAwait(false);
        var old = TransportProxyState.Parse("{\"version\":2,\"selections\":[{\"config\":\"old\",\"reference\":null,\"enabled\":"
            + (enabled ? "true" : "false") + "}]}");
        Assert.True(await _store.TrySaveTransportProxyStateAsync(old with { Revision = 1 }, 0).ConfigureAwait(false));
        var offer = Offer(new OfferedProxyCatalog(1, Source, [Proxy("provider")]));
        await _catalog.SynchronizeAsync("old", target, offer, 51820).ConfigureAwait(false);
        var selected = await new TransportProxyCatalog(_store).SelectionAsync("old").ConfigureAwait(false);
        Assert.Equal("provider", selected.Reference!.Id);
        Assert.False(selected.Enabled);
        Assert.False(selected.UserChosen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOldConcreteSelectionRetainsItsUsage(bool enabled)
    {
        var payload = "{\"version\":2,\"selections\":[{\"config\":\"old\",\"reference\":{\"source\":\"source\",\"id\":\"proxy\"},\"enabled\":"
            + (enabled ? "true" : "false") + "}]}";
        var state = TransportProxyState.Parse(payload);
        var selected = Assert.Single(TransportProxyState.Parse(state.ToPayload()).Selections);
        Assert.Equal(new ProxyReference("source", "proxy"), selected.Reference);
        Assert.Equal(enabled, selected.Enabled);
        Assert.True(selected.UserChosen);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task VerifiedDefaultAndPriorityApplyToAnUntouchedProfile(bool fromConfig, bool automatic)
    {
        const string config = "fresh";
        var issuer = Key("server");
        var target = await ConfigAsync(config, issuer).ConfigureAwait(false);
        var text = await _store.GetConfigTextAsync(config).ConfigureAwait(false);
        var firstProxy = Proxy("linked");
        var secondProxy = Proxy("fallback");
        var items = new[] { firstProxy, secondProxy };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var provider = SignedCatalog(key, Source, issuer, items) with { Version = 2, Automatic = automatic };

        if (!fromConfig)
        {
            var legacyHello = ModernOffer(provider);
            await _catalog.SynchronizeAsync(config, target, legacyHello, 51820).ConfigureAwait(false);
            var held = await _catalog.ResolveAsync(config).ConfigureAwait(false);
            Assert.Null(held);
        }

        var enabled = SignedPolicy(key, provider, true);
        if (fromConfig)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(enabled, Web);
            var payload = Convert.ToBase64String(bytes);
            var imported = $"# AmneziaGeo Proxy List = {payload}\n{text}";
            await _store.SaveConfigAsync(config, imported).ConfigureAwait(false);
        }
        else
        {
            var hello = ModernOffer(enabled);
            await _catalog.SynchronizeAsync(config, target, hello, 51820).ConfigureAwait(false);
        }

        var linked = SignedReference(firstProxy.Id);
        var fallback = SignedReference(secondProxy.Id);
        var planned = await _catalog.FailoverPlanAsync(config).ConfigureAwait(false);
        Assert.True(planned.Enabled);
        Assert.True(planned.FollowServerOrder);
        Assert.Equal([linked, fallback], planned.Order);
        var selected = await _catalog.ResolveAsync(config).ConfigureAwait(false);
        Assert.Equal(linked, selected?.Record.Reference);

        var reversed = new[] { secondProxy, firstProxy };
        var reversedCatalog = provider with { Items = reversed };
        var orderUpdated = SignedPolicy(key, reversedCatalog, true);
        var reorderedHello = ModernOffer(orderUpdated);
        await _catalog.SynchronizeAsync(config, target, reorderedHello, 51820).ConfigureAwait(false);
        var next = await _catalog.FailoverAsync(config).ConfigureAwait(false);
        Assert.Equal([fallback, linked], next);

        var disabled = SignedPolicy(key, orderUpdated, false);
        var disabledHello = ModernOffer(disabled);
        await _catalog.SynchronizeAsync(config, target, disabledHello, 51820).ConfigureAwait(false);
        var stopped = await _catalog.ResolveAsync(config).ConfigureAwait(false);
        Assert.Null(stopped);
        var plan = await _catalog.FailoverPlanAsync(config).ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.Equal([fallback, linked], plan.Order);
    }

    [Fact]
    public async Task ManualChoicesSurviveProviderUpdatesAndOrderModeChanges()
    {
        const string config = "office";
        var issuer = Key("server");
        var target = await ConfigAsync(config, issuer).ConfigureAwait(false);
        var firstProxy = Proxy("preferred");
        var secondProxy = Proxy("backup");
        var thirdProxy = Proxy("new");
        var initial = new[] { firstProxy, secondProxy };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var provider = SignedCatalog(key, Source, issuer, initial) with { Version = 2, Automatic = true };
        var oldOffer = ModernOffer(provider);
        await _catalog.SynchronizeAsync(config, target, oldOffer, 51820).ConfigureAwait(false);
        await _catalog.EnsureSelectionAsync(config).ConfigureAwait(false);

        var first = SignedReference(firstProxy.Id);
        var second = SignedReference(secondProxy.Id);
        var third = SignedReference(thirdProxy.Id);
        var originalState = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        var original = Assert.Single(originalState.Selections);
        var originalOrder = new[] { second, first };
        var originallyDisabled = new[] { first };
        var oldChoice = original with
        {
            UserChosen = true, Enabled = false, Order = originalOrder, Disabled = originallyDisabled,
        };
        var legacyState = originalState with { Revision = originalState.Revision + 1, Selections = [oldChoice] };
        var stored = await _store.TrySaveTransportProxyStateAsync(legacyState, originalState.Revision).ConfigureAwait(false);
        Assert.True(stored);

        var withThird = new[] { firstProxy, secondProxy, thirdProxy };
        var expandedCatalog = provider with { Items = withThird };
        var published = SignedPolicy(key, expandedCatalog, true);
        var newOffer = ModernOffer(published);
        await _catalog.SynchronizeAsync(config, target, newOffer, 51820).ConfigureAwait(false);
        var held = await _catalog.FailoverPlanAsync(config).ConfigureAwait(false);
        Assert.False(held.Enabled);
        Assert.False(held.FollowServerOrder);
        Assert.Equal([second, first, third], held.Order);
        Assert.Equal([first], held.Disabled);

        var serverPlan = await ModeAsync("server").ConfigureAwait(false);
        Assert.False(serverPlan.Enabled);
        Assert.True(serverPlan.FollowServerOrder);
        Assert.Equal([first, second, third], serverPlan.Order);

        var running = await ModeAsync("on").ConfigureAwait(false);
        Assert.True(running.Enabled);
        var updated = running with { Disabled = [first, third] };
        var afterSelection = await SaveAsync(updated).ConfigureAwait(false);
        Assert.True(afterSelection.FollowServerOrder);

        var reordered = new[] { thirdProxy, firstProxy, secondProxy };
        var reorderedCatalog = published with { Items = reordered };
        var changed = SignedPolicy(key, reorderedCatalog, true);
        var changedHello = ModernOffer(changed);
        await _catalog.SynchronizeAsync(config, target, changedHello, 51820).ConfigureAwait(false);
        var fromServer = await _catalog.FailoverPlanAsync(config).ConfigureAwait(false);
        Assert.Equal([third, first, second], fromServer.Order);
        Assert.Equal([first, third], fromServer.Disabled);
        var candidates = await _catalog.FailoverAsync(config).ConfigureAwait(false);
        Assert.Equal([second], candidates);

        var custom = await ModeAsync("custom").ConfigureAwait(false);
        Assert.True(custom.Enabled);
        Assert.False(custom.FollowServerOrder);
        Assert.Equal([second, first, third], custom.Order);
        Assert.Equal([first, third], custom.Disabled);

        async Task<ProxyFailoverPlan> ModeAsync(string command)
        {
            var request = new IpcCommand(IpcContract.OpProxyFailover, [config, command]);
            var ack = await TransportProxyCommands.TryExecuteAsync(_store, request).ConfigureAwait(false);
            Assert.NotNull(ack);
            Assert.True(ack.Ok, ack.Message);
            var payload = JsonSerializer.Deserialize<ProxyFailoverPlan>(ack.Message, IpcJson.Options);
            return Assert.IsType<ProxyFailoverPlan>(payload);
        }

        async Task<ProxyFailoverPlan> SaveAsync(ProxyFailoverPlan plan)
        {
            var data = JsonSerializer.Serialize(plan, IpcJson.Options);
            var request = new IpcCommand(IpcContract.OpProxyFailover, [config, data, "selection"]);
            var ack = await TransportProxyCommands.TryExecuteAsync(_store, request).ConfigureAwait(false);
            Assert.NotNull(ack);
            Assert.True(ack.Ok, ack.Message);
            var payload = JsonSerializer.Deserialize<ProxyFailoverPlan>(ack.Message, IpcJson.Options);
            return Assert.IsType<ProxyFailoverPlan>(payload);
        }
    }

    [Fact]
    public async Task AnExplicitOffChoiceBeforeAnyPublicationSurvivesItsFirstDefault()
    {
        const string config = "empty";
        var issuer = Key("server");
        var target = await ConfigAsync(config, issuer).ConfigureAwait(false);
        await _catalog.SetUsageAsync(config, false).ConfigureAwait(false);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var proxy = Proxy("linked");
        var items = new[] { proxy };
        var unsignedPolicy = SignedCatalog(key, Source, issuer, items) with { Version = 2, Automatic = false };
        var policy = SignedPolicy(key, unsignedPolicy, true);
        var hello = ModernOffer(policy);
        await _catalog.SynchronizeAsync(config, target, hello, 51820).ConfigureAwait(false);
        var enabled = await _catalog.ResolveAsync(config).ConfigureAwait(false);
        Assert.Null(enabled);
        var choice = await _catalog.SelectionAsync(config).ConfigureAwait(false);
        Assert.True(choice.UserChosen);
        var plan = await _catalog.FailoverPlanAsync(config).ConfigureAwait(false);
        Assert.False(plan.Enabled);
        Assert.True(plan.FollowServerOrder);
        var linked = SignedReference(proxy.Id);
        Assert.Equal([linked], plan.Order);
        Assert.Empty(plan.Disabled);
        await _catalog.SetUsageAsync(config, true).ConfigureAwait(false);
        var selected = await _catalog.ResolveAsync(config).ConfigureAwait(false);
        Assert.Equal(linked, selected?.Record.Reference);
    }

    [Fact]
    public void ThePolicySignatureBindsUsageOrderAndCompleteProxyDefinitions()
    {
        var issuer = Key("server");
        var first = Proxy("one") with { Name = "Сервер №1" };
        var second = Proxy("two");
        var items = new[] { first, second };
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var offered = SignedCatalog(key, Source, issuer, items) with { Version = 2, Automatic = true };
        var signed = SignedPolicy(key, offered, true);
        var payload = JsonSerializer.SerializeToUtf8Bytes(signed, Web);
        using var valid = JsonDocument.Parse(payload);
        var verified = OfferedProxyCatalog.Read(valid.RootElement);
        Assert.NotNull(verified);

        var reversed = new[] { second, first };
        var rerouted = first with { Path = "new-path" };
        var changedDefinitions = new[] { rerouted, second };
        var invalidPolicies = new[]
        {
            signed with { Items = reversed },
            signed with { Items = changedDefinitions },
            signed with { UseProxyByDefault = false },
            signed with { Automatic = false },
            signed with { PolicySignature = null },
            signed with { Proof = null },
        };
        foreach (var policy in invalidPolicies)
        {
            Reject(policy);
        }

        var wire = Encoding.UTF8.GetString(payload);
        var duplicateRoot = "{\"UseProxyByDefault\":false," + wire[1..];
        var duplicateEntry = wire.Replace("\"path\":\"transport\"", "\"Path\":\"other\",\"path\":\"transport\"", StringComparison.Ordinal);
        using var badRoot = JsonDocument.Parse(duplicateRoot);
        using var badEntry = JsonDocument.Parse(duplicateEntry);
        var repeatedRoot = OfferedProxyCatalog.Read(badRoot.RootElement);
        var repeatedEntry = OfferedProxyCatalog.Read(badEntry.RootElement);
        Assert.Null(repeatedRoot);
        Assert.Null(repeatedEntry);

        static void Reject(OfferedProxyCatalog candidate)
        {
            var body = JsonSerializer.SerializeToElement(candidate, Web);
            var rejected = OfferedProxyCatalog.Read(body);
            Assert.Null(rejected);
        }
    }

    private async Task<ServiceTarget> ConfigAsync(string name, string issuer, int port = 51820)
    {
        var text = $"""
                    [Interface]
                    PrivateKey = {Key("client-" + name)}
                    Address = 10.8.0.2/32

                    [Peer]
                    PublicKey = {issuer}
                    Endpoint = vpn-{name}.example.net:{port}
                    AllowedIPs = 0.0.0.0/0
                    """;
        await _store.SaveConfigAsync(name, text).ConfigureAwait(false);
        return ConfigServices.Target(text)!;
    }

    private async Task<TransportProxyPublication> PublicationAsync(string name) => Assert.Single(
        (await _store.GetTransportProxyStateAsync().ConfigureAwait(false)).Publications.Where(one => one.Publisher == name && one.Slot == "catalog"));

    private static async Task FaultAsync(string code, Func<Task> action)
    {
        var error = await Assert.ThrowsAsync<TransportProxyFault>(action).ConfigureAwait(false);
        Assert.Equal(code, error.Code);
    }

    private static string Key(string value) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static ProxyReference SignedReference(string id) => new(ProxySourceIdentity.Signed(Source), id);

    private static OfferedProxy Proxy(string id, string credential = "credential") => new(id, "Proxy " + id,
        "websocket", "cdn.example.net", 443, "transport", new OfferedProxyTls("cdn.example.net", ""),
        new OfferedProxyAuth("bearer", credential), Updated);

    private static ServerOffer LegacyOffer(int port, string path) => new("1", "phone", new Dictionary<string, JsonElement>
    {
        [ServerOffer.WebSocketFeature] = JsonSerializer.SerializeToElement(new { port, path }, Web),
    });

    private static ServerOffer Offer(OfferedProxyCatalog catalog) => new("1", "phone", new Dictionary<string, JsonElement>
    {
        [ServerOffer.ProxiesFeature] = JsonSerializer.SerializeToElement(catalog, Web),
    });

    private static ServerOffer SignedOffer(ECDsa key, string issuer, IReadOnlyList<OfferedProxy> items) =>
        Offer(SignedCatalog(key, Source, issuer, items));

    private static ServerOffer ModernOffer(OfferedProxyCatalog catalog)
    {
        var body = JsonSerializer.SerializeToElement(catalog, Web);
        var features = new Dictionary<string, JsonElement> { [ServerOffer.ProxiesV2Feature] = body };
        return new ServerOffer("1", "phone", features);
    }

    private static OfferedProxyCatalog SignedPolicy(ECDsa key, OfferedProxyCatalog catalog, bool enabled)
    {
        var items = JsonSerializer.SerializeToElement(catalog.Items, Web);
        var canonicalText = Canonical(items);
        var canonical = Encoding.UTF8.GetBytes(canonicalText);
        var digest = SHA256.HashData(canonical);
        var fingerprint = Convert.ToBase64String(digest);
        var automatic = catalog.Automatic == true ? "1" : "0";
        var usage = enabled ? "1" : "0";
        var payload = $"amneziageo.proxy-policy.v1\n{catalog.Source}\n{catalog.Proof!.Issuer}\n{automatic}\n{usage}\n{fingerprint}";
        var message = Encoding.UTF8.GetBytes(payload);
        var signature = key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var encoded = Convert.ToBase64String(signature);
        return catalog with { UseProxyByDefault = enabled, PolicySignature = encoded };

        static string Canonical(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Object)
            {
                var fields = element.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => JsonSerializer.Serialize(property.Name, Web) + ":" + Canonical(property.Value));
                return "{" + string.Join(',', fields) + "}";
            }

            if (element.ValueKind == JsonValueKind.Array)
            {
                var values = element.EnumerateArray().Select(Canonical);
                return "[" + string.Join(',', values) + "]";
            }

            return element.ValueKind == JsonValueKind.String ? JsonSerializer.Serialize(element.GetString(), Web) : element.GetRawText();
        }
    }

    private static OfferedProxyCatalog SignedCatalog(ECDsa key, string source, string issuer, IReadOnlyList<OfferedProxy> items)
    {
        var message = Encoding.UTF8.GetBytes("amneziageo.proxy-source.v1\n" + Guid.Parse(source).ToString("D") + "\n" + issuer);
        var proof = new OfferedProxySourceProof(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), issuer,
            Convert.ToBase64String(key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        return new OfferedProxyCatalog(1, source, items, proof);
    }
}
