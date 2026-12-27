using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InitialFetchRetriesOnlyWhileTheImportedTextStillMatches(bool edit)
    {
        const string config = "untouched";
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler { Fault = "marker", NorthLinks = Alternate };
        using var http = SubscriptionHttp.For(panel);
        using var issuer = new XraySignedHelloTests();
        var id = North[5..];
        var profile = Guid.Parse(id);
        var exported = issuer.Export(Vless, profile: profile);
        var ticket = XrayHelloVerifier.ReadTicket(exported);
        Assert.NotNull(ticket);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var original = new[] { config, exported };
        var imported = await ProfileLinkImport.SaveAsync(_store, original, true, SaveAsync, Ignore, ct).ConfigureAwait(false);
        Assert.True(imported.Ok);
        var announced = HashText(panel.NorthLinks);
        var allowed = XrayHelloVerifier.Fingerprint(panel.NorthLinks);
        var features = new
        {
            subscription = new { url = NativeXrayUrl, revision = panel.Revision, configurationRevision = announced },
            xrayProfile = new
            {
                ticket.Issuer, ticket.Node, ticket.Profile, ticket.Subscription, ticket.Member,
                variants = new[] { allowed },
            },
        };
        var packet = new { server = "amneziageo", version = "1", client = "sample", features };
        var payload = JsonSerializer.Serialize(packet, JsonSerializerOptions.Web);
        var offer = ServerOffer.Parse(payload);
        var now = DateTimeOffset.UtcNow;
        var bound = await SubscriptionBinding.BindXrayAsync(_store, config, Vless, offer, now, ct).ConfigureAwait(false);
        Assert.True(bound);

        var failed = await service.CheckForConfigAsync(config, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        Assert.Equal(1, panel.Requests);
        var waiting = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Revision, waiting.Offered);
        Assert.Empty(waiting.Revision);
        var initial = await MemberAsync().ConfigureAwait(false);
        Assert.Equal(announced, initial.AnnouncedHash);
        Assert.Empty(initial.AppliedHash);
        var fingerprint = ConfigurationRevision.Of(Vless);
        Assert.Equal(fingerprint, initial.InitialHash);

        if (edit)
        {
            var replacement = new[] { config, Other };
            var updated = await ProfileLinkImport.SaveAsync(_store, replacement, false, SaveAsync, Ignore, ct).ConfigureAwait(false);
            Assert.True(updated.Ok);
        }

        panel.Fault = string.Empty;
        var retry = await service.CheckForConfigAsync(config, ct).ConfigureAwait(false);
        Assert.Equal(4, panel.Requests);
        Assert.NotEqual(edit, retry.Ack.Ok);
        var expected = edit ? Other : Alternate;
        var actual = _library.Text(config);
        Assert.Equal(expected, actual);
        var held = await Stored().ConfigureAwait(false);
        var after = await MemberAsync().ConfigureAwait(false);
        if (edit)
        {
            Assert.Equal(initial, after);
            Assert.Empty(held.Revision);
        }
        else
        {
            var applied = ConfigurationRevision.Of(Alternate);
            Assert.Equal(applied, after.AppliedHash);
            Assert.Empty(after.InitialHash);
            Assert.Equal(panel.Revision, held.Revision);
        }

        async Task<SubscriptionProfile> MemberAsync()
        {
            var members = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var member = Assert.Single(members);
            Assert.NotNull(member.Profile);
            return member.Profile;
        }

        async Task<IpcAck> SaveAsync(IReadOnlyList<string> args, CancellationToken token)
        {
            await _store.SaveConfigAsync(args[0], args[1], token).ConfigureAwait(false);
            await _library.EditAsync(args[0], args[1], token).ConfigureAwait(false);
            return new IpcAck(true, string.Empty);
        }

        static void Ignore(string name, string text)
        {
        }
    }
}
#pragma warning restore xUnit1030
