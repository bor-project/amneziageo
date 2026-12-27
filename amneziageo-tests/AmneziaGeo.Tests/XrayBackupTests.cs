using System.Text;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class XraySignedHelloTests
{
    [Fact]
    public async Task BackupTransfersSignedProfilesAndSubscriptionsWithoutCloningInstallation()
    {
        const string name = "signed";
        const string url = "https://example.test/secret-subscription";
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-transfer-");
        var source = Path.Combine(folder.FullName, "state.db");
        var snapshot = Path.Combine(folder.FullName, "backup.db");
        var installed = Path.Combine(folder.FullName, "installed.db");
        var store = new SqliteStateStore(source);
        var transferred = new SqliteStateStore(snapshot);
        var current = new SqliteStateStore(installed);
        var link = Export(Link);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await current.InitializeAsync(ct).ConfigureAwait(false);
            var originalId = await XrayOrigin.HwidAsync(store, ct).ConfigureAwait(false);
            var localId = await XrayOrigin.HwidAsync(current, ct).ConfigureAwait(false);
            await store.SaveConfigAsync(name, Link, ct).ConfigureAwait(false);
            var imported = await XrayOrigin.ImportAsync(store, name, link, ct).ConfigureAwait(false);
            Assert.True(imported);
            var subscription = new Subscription("sub", url);
            var profile = new SubscriptionProfile("test", 0) { Variants = Link };
            var member = new SubscriptionMember("sub", "signed", name) { Profile = profile };
            await store.SaveSubscriptionAsync(subscription, ct).ConfigureAwait(false);
            await store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);
            await store.BackupToAsync(snapshot, ct).ConfigureAwait(false);
            await SqliteStateStore.ValidateBackupAsync(snapshot, ct).ConfigureAwait(false);

            var sourceKey = source + ".secrets";
            var snapshotKey = snapshot + ".secrets";
            var installedKey = installed + ".secrets";
            var sourceBytes = await File.ReadAllBytesAsync(sourceKey, ct).ConfigureAwait(false);
            var snapshotBytes = await File.ReadAllBytesAsync(snapshotKey, ct).ConfigureAwait(false);
            Assert.NotEqual(sourceBytes, snapshotBytes);
            store.ClearPool();
            foreach (var path in new[] { source, snapshot })
            {
                var bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                var raw = Encoding.UTF8.GetString(bytes);
                Assert.DoesNotContain(Link, raw, StringComparison.Ordinal);
                Assert.DoesNotContain(url, raw, StringComparison.Ordinal);
                Assert.DoesNotContain(originalId, raw, StringComparison.Ordinal);
            }

            var missing = await transferred.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
            Assert.Null(missing);
            var freshId = await XrayOrigin.HwidAsync(transferred, ct).ConfigureAwait(false);
            Assert.NotEqual(originalId, freshId);
            transferred.ClearPool();
            await SqliteStateStore.PreserveInstallationAsync(current, snapshot, ct).ConfigureAwait(false);
            var suspended = await current.SuspendAsync(ct).ConfigureAwait(false);
            await using (suspended.ConfigureAwait(false))
            {
                File.Move(snapshot, installed, true);
                File.Move(snapshotKey, installedKey, true);
            }

            var afterId = await XrayOrigin.HwidAsync(current, ct).ConfigureAwait(false);
            Assert.Equal(localId, afterId);
            var text = await current.GetConfigTextAsync(name, ct).ConfigureAwait(false);
            Assert.Equal(Link, text);
            var exported = await XrayOrigin.ExportAsync(current, name, ct).ConfigureAwait(false);
            Assert.Equal(link, exported);
            var list = await current.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var entry = Assert.Single(list);
            Assert.Equal(url, entry.Url);
            var members = await current.ListSubscriptionMembersAsync("sub", ct).ConfigureAwait(false);
            var stored = Assert.Single(members);
            Assert.Equal(Link, stored.Profile?.Variants);
        }
        finally
        {
            store.ClearPool();
            transferred.ClearPool();
            current.ClearPool();
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RejectsMissingOrWrongBackupKeyAndAcceptsLegacyPlaintext()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("ag-bad-key-");
        var source = Path.Combine(folder.FullName, "state.db");
        var snapshot = Path.Combine(folder.FullName, "backup.db");
        var legacy = Path.Combine(folder.FullName, "plain.db");
        var key = snapshot + ".secrets";
        var store = new SqliteStateStore(source);
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await store.SetSettingAsync("theme", "dark", ct).ConfigureAwait(false);
            await store.BackupToAsync(legacy, ct).ConfigureAwait(false);
            await SqliteStateStore.ValidateBackupAsync(legacy, ct).ConfigureAwait(false);
            var legacyKey = legacy + ".secrets";
            var hasLegacyKey = File.Exists(legacyKey);
            Assert.False(hasLegacyKey);
            await store.SaveConfigAsync("signed", Link, ct).ConfigureAwait(false);
            await store.BackupToAsync(snapshot, ct).ConfigureAwait(false);
            File.Delete(key);
            await Assert.ThrowsAsync<InvalidDataException>(ValidateAsync).ConfigureAwait(false);
            var recreated = File.Exists(key);
            Assert.False(recreated);
            var wrongKey = new byte[32];
            await File.WriteAllBytesAsync(key, wrongKey, ct).ConfigureAwait(false);
            await Assert.ThrowsAsync<InvalidDataException>(ValidateAsync).ConfigureAwait(false);
            var original = await store.GetConfigTextAsync("signed", ct).ConfigureAwait(false);
            Assert.Equal(Link, original);
        }
        finally
        {
            store.ClearPool();
            folder.Delete(recursive: true);
        }

        Task ValidateAsync() => SqliteStateStore.ValidateBackupAsync(snapshot, ct);
    }
}
