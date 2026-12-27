using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class XraySignedHelloTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReimportKeepsWorkingProfileAndReturnsOriginalOnlyForExport(bool separateLibrary)
    {
        const string name = "custom-name";
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-signed-import-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var library = separateLibrary ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        var writes = 0;
        var refreshes = new List<string>();
        var original = Export(Link);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var first = new[] { name, original };
            var imported = await ProfileLinkImport.SaveAsync(store, first, true, WriteAsync, Refresh, ct, library)
                .ConfigureAwait(false);
            Assert.True(imported.Ok);
            var transport = new ConfigTransport(name, false, 1340, MtuMode: MtuMode.Custom);
            await store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);

            var working = await TextAsync().ConfigureAwait(false);
            Assert.Equal(Link, working);
            await XrayOrigin.UpdateLinkAsync(store, name, Link, Next, ct).ConfigureAwait(false);
            if (library is null)
            {
                await store.SaveConfigAsync(name, Next, ct).ConfigureAwait(false);
            }
            else
            {
                library[name] = Next;
            }

            var repeated = new[] { "another-name", original };
            var result = await ProfileLinkImport.SaveAsync(store, repeated, true, WriteAsync, Refresh, ct, library)
                .ConfigureAwait(false);
            Assert.True(result.Ok);
            Assert.Equal(name, result.ImportedConfig);
            Assert.Equal(1, writes);
            Assert.Equal(2, refreshes.Count);
            Assert.Equal(Link, refreshes[0]);
            Assert.Equal(Next, refreshes[1]);

            var settings = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            Assert.Equal(1340, settings?.Mtu);
            var current = await TextAsync().ConfigureAwait(false);
            Assert.Equal(Next, current);
            var show = await ProfileLinkImport.ReadAsync(store, [name], current, ct).ConfigureAwait(false);
            Assert.Equal(Next, show.Message);
            var share = await ProfileLinkImport.ReadAsync(store, [name, IpcContract.ExportLink], current, ct)
                .ConfigureAwait(false);
            Assert.Equal(original, share.Message);

            var edit = new[] { name, Link };
            var edited = await ProfileLinkImport.SaveAsync(store, edit, false, WriteAsync, Refresh, ct, library)
                .ConfigureAwait(false);
            Assert.True(edited.Ok);
            var afterEdit = await TextAsync().ConfigureAwait(false);
            var exported = await ProfileLinkImport.ReadAsync(store, [name, IpcContract.ExportLink], afterEdit, ct)
                .ConfigureAwait(false);
            Assert.Equal(Link, exported.Message);
        }
        finally
        {
            store.ClearPool();
            folder.Delete(recursive: true);
        }

        async Task<string> TextAsync()
        {
            var text = library is null ? await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) : library[name];
            return Assert.IsType<string>(text);
        }

        async Task<IpcAck> WriteAsync(IReadOnlyList<string> input, CancellationToken token)
        {
            writes++;
            Assert.DoesNotContain("ag-hello", input[1], StringComparison.Ordinal);
            if (library is null)
            {
                await store.SaveConfigAsync(input[0], input[1], token).ConfigureAwait(false);
            }
            else
            {
                library[input[0]] = input[1];
            }

            return new IpcAck(true, string.Empty);
        }

        void Refresh(string config, string current)
        {
            Assert.Equal(name, config);
            refreshes.Add(current);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReimportDoesNotAttachAnUnrelatedLocalCopy(bool separateLibrary)
    {
        const string local = "manual";
        const string named = "signed";
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-independent-import-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var library = separateLibrary ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        var stored = new List<string>();
        var refreshed = new List<string>();
        var original = Export(Link);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await WriteAsync([local, Link], ct).ConfigureAwait(false);
            var transport = new ConfigTransport(local, false, 1352, MtuMode: MtuMode.Custom);
            await store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);

            var first = await ProfileLinkImport.SaveAsync(store, [named, original], true, WriteAsync, Refresh, ct, library)
                .ConfigureAwait(false);
            var repeat = await ProfileLinkImport.SaveAsync(store, [local, original], true, WriteAsync, Refresh, ct, library)
                .ConfigureAwait(false);

            Assert.True(first.Ok);
            Assert.True(repeat.Ok);
            Assert.Equal(named, repeat.ImportedConfig);
            Assert.Equal([local, named], stored);
            Assert.Equal([named, named], refreshed);
            var text = library is null ? await store.GetConfigTextAsync(local, ct).ConfigureAwait(false) : library[local];
            Assert.Equal(Link, text);
            var localSource = await XrayOrigin.ExportAsync(store, local, ct, text).ConfigureAwait(false);
            Assert.Null(localSource);
            var after = await store.GetConfigTransportAsync(local, ct).ConfigureAwait(false);
            Assert.Equal(1352, after?.Mtu);
        }
        finally
        {
            store.ClearPool();
            folder.Delete(recursive: true);
        }

        async Task<IpcAck> WriteAsync(IReadOnlyList<string> input, CancellationToken token)
        {
            stored.Add(input[0]);
            if (library is null)
            {
                await store.SaveConfigAsync(input[0], input[1], token).ConfigureAwait(false);
            }
            else
            {
                library.Add(input[0], input[1]);
            }

            return new IpcAck(true, string.Empty);
        }

        void Refresh(string config, string current)
        {
            Assert.Equal(Link, current);
            refreshed.Add(config);
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task ReimportOnlyReattachesKnownSubscriptionContent(
        bool changed,
        bool secondary,
        bool accepted)
    {
        const string profile = "typed";
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-reimport-content-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var original = Export(Link);
        var ticket = XrayHelloVerifier.ReadTicket(original);
        Assert.NotNull(ticket);
        var manual = Link.Replace("a.example", "other.example", StringComparison.Ordinal);
        var current = changed ? manual : secondary ? Next : Link;
        var refreshed = false;
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await store.SaveConfigAsync(profile, current, ct).ConfigureAwait(false);
            var source = new Subscription("source", Feed);
            await store.SaveSubscriptionAsync(source, ct).ConfigureAwait(false);
            var hash = ConfigurationRevision.Of(Link);
            var issuer = ticket.Issuer.ToString("D");
            var snapshot = new SubscriptionProfile(ticket.Member, 0)
            {
                Issuer = issuer,
                SourceId = ticket.Subscription,
                AppliedHash = hash,
                Variants = Link + "\n" + Next,
            };
            var member = new SubscriptionMember(source.Name, ticket.Member, profile) { Profile = snapshot };
            await store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);

            var result = await ProfileLinkImport.SaveAsync(store, ["copy", original], true, WriteAsync, Refresh, ct)
                .ConfigureAwait(false);

            Assert.Equal(accepted, result.Ok);
            Assert.Equal(accepted, refreshed);
            var after = await store.GetConfigTextAsync(profile, ct).ConfigureAwait(false);
            Assert.Equal(current, after);
            var export = await XrayOrigin.ExportAsync(store, profile, ct).ConfigureAwait(false);
            var expected = accepted ? original : null;
            Assert.Equal(expected, export);
        }
        finally
        {
            store.ClearPool();
            folder.Delete(recursive: true);
        }

        static Task<IpcAck> WriteAsync(IReadOnlyList<string> _, CancellationToken token)
        {
            throw new InvalidOperationException("Reimport must not create another profile.");
        }

        void Refresh(string config, string text)
        {
            Assert.Equal(profile, config);
            Assert.Equal(current, text);
            refreshed = true;
        }
    }

    [Fact]
    public void ManuallyInsertedSignedLinkDoesNotBringHelloIntoABundle()
    {
        var signed = Export(Link);
        var source = new PortableBundle.ConfigBlock("node", signed, null, null);
        var bundle = new PortableBundle.Bundle(PortableBundle.FormatTag, 3, [source], []);
        var external = System.Text.Json.JsonSerializer.Serialize(bundle);

        var restored = PortableBundle.Deserialize(external);
        var profile = Assert.Single(restored!.Configs);

        Assert.Equal(Link, profile.ConfigText);
        var ticket = XrayHelloVerifier.ReadTicket(profile.ConfigText);
        Assert.Null(ticket);
    }

    [Fact]
    public async Task InstallationAndOriginalSurviveRestartOutsidePublicSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-signed-state-");
        var path = Path.Combine(folder.FullName, "state.db");
        var store = new SqliteStateStore(path);
        var second = new SqliteStateStore(path);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await second.InitializeAsync(ct).ConfigureAwait(false);
            var ids = Enumerable.Range(0, 20).Select(i =>
            {
                var state = i % 2 == 0 ? store : second;
                return XrayOrigin.HwidAsync(state, ct);
            });
            var values = await Task.WhenAll(ids).ConfigureAwait(false);
            var distinct = values.Distinct(StringComparer.Ordinal);
            var expected = Assert.Single(distinct);
            var original = Export(Link);
            await store.SaveConfigAsync("one", Link, ct).ConfigureAwait(false);
            var imported = await XrayOrigin.ImportAsync(store, "one", original, ct).ConfigureAwait(false);
            Assert.True(imported);
            var visible = await store.GetSettingsAsync(ct).ConfigureAwait(false);
            Assert.DoesNotContain(XrayOrigin.InstallationKey, visible.Keys);
            Assert.DoesNotContain("xray-origin:one", visible.Keys);

            store.ClearPool();
            var reopened = await XrayOrigin.HwidAsync(second, ct).ConfigureAwait(false);
            var exported = await XrayOrigin.ExportAsync(second, "one", ct).ConfigureAwait(false);
            Assert.Equal(expected, reopened);
            Assert.Equal(original, exported);
            second.ClearPool();
            var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            var raw = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.DoesNotContain(expected, raw, StringComparison.Ordinal);
            Assert.DoesNotContain("ag-hello=", raw, StringComparison.Ordinal);
        }
        finally
        {
            store.ClearPool();
            second.ClearPool();
            folder.Delete(recursive: true);
        }
    }
}
