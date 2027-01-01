using System.Net;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    private const string NativeUrl = "https://panel.example/prefix/feed/id?k=1&format=mixed";
    private const string NativeXrayUrl = "https://panel.example/prefix/feed/id?k=1&format=xray";
    private const string North = "xray-3fe8a63f-7163-4843-9dfa-3759f177d190";
    private const string South = "xray-b70cf6ed-3803-445e-b3ba-482158d5663a";
    private const string Alternate = "vless://11111111-2222-3333-4444-555555555555@two.example:443?security=tls&type=ws&path=%2Fa#Paris";
    private const string Other = "vless://11111111-2222-3333-4444-555555555555@three.example:443?security=tls&type=ws&path=%2Fb#Paris";

    [Fact]
    public async Task MixedCatalogRetainsOrderVariantAndNamesByMember()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Equal(3, first.Added);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        Assert.Equal("71", members[0].MemberId);
        Assert.Equal(North, members[1].MemberId);
        Assert.Equal(South, members[2].MemberId);
        Assert.Equal(panel.NorthLinks, members[1].Variants);
        Assert.Equal(Vless, _library.Text(members[1].ConfigName));
        var selected = members[1].ConfigName;
        await _library.EditAsync(selected, Alternate, ct).ConfigureAwait(false);
        panel.NorthName = "Changed";
        panel.NorthLinks = Alternate + "\n" + Vless;
        panel.SouthLinks = Other.Replace("three.example", "moved.example", StringComparison.Ordinal);
        var again = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(again.Ack.Ok, again.Ack.Message);
        Assert.Equal(0, again.Added);
        Assert.Equal(1, again.Updated);
        Assert.Equal(Alternate, _library.Text(selected));
        Assert.Equal(panel.SouthLinks, _library.Text(members[2].ConfigName));
        Assert.Equal(3, _library.Names.Count);
        Assert.False(panel.SawDevice);
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("hash")]
    [InlineData("corrupt")]
    [InlineData("write")]
    [InlineData("partial")]
    [InlineData("weak")]
    [InlineData("marker")]
    public async Task NativeCatalogRejectedSnapshotPreservesAppliedState(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var original = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(original.Ack.Ok, original.Ack.Message);
        var current = await Stored().ConfigureAwait(false);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        panel.NorthLinks = Alternate;
        panel.SouthLinks = Other.Replace("three.example", "changed.example", StringComparison.Ordinal);
        panel.Fault = fault;
        if (fault == "write")
        {
            _library.FailNextEdit = members[2].ConfigName;
        }

        var attempted = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.False(attempted.Ack.Ok);
        var held = await Stored().ConfigureAwait(false);
        var after = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        Assert.Equal(current.Revision, held.Revision);
        Assert.Equal(members, after);
        Assert.Equal(Vless, _library.Text(members[1].ConfigName));
        Assert.Equal(Other, _library.Text(members[2].ConfigName));
        Assert.False(panel.Escaped);
    }

    [Fact]
    public async Task BoundProfileFetchesBeforeMarkingAppliedAndUsesOneDevice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var origin = new Subscription("native", NativeXrayUrl, Offered: panel.Revision, FromHello: true);
        var allowed = XrayHelloVerifier.Fingerprint(Vless) + "\n" + XrayHelloVerifier.Fingerprint(Alternate);
        var profile = new SubscriptionProfile(North, 0)
        {
            Issuer = "cf287ed1-eed2-49aa-b705-e0f6fadb144d",
            SourceId = new string('b', 64),
            AnnouncedHash = HashText(panel.NorthLinks),
            Allowed = allowed,
        };
        var member = new SubscriptionMember("native", North, "my-phone") { Profile = profile };
        await _store.SaveSubscriptionAsync(origin, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);
        await _library.AddAsync("my-phone", Vless, ct).ConfigureAwait(false);
        var outcome = await service.CheckForConfigAsync("my-phone", ct).ConfigureAwait(false);
        Assert.True(outcome.Ack.Ok, outcome.Ack.Message);
        Assert.Equal(3, panel.Requests);
        Assert.True(panel.SawDevice);
        Assert.False(panel.ChangedDevice);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Revision, saved.Revision);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var only = Assert.Single(members);
        Assert.Equal(panel.NorthLinks, only.Variants);
        Assert.Equal("my-phone", only.ConfigName);
        var refresher = new SubscriptionRefresher(http, _store, _library);
        var since = DateTimeOffset.UtcNow;
        var repeat = await refresher.AutoRefreshAsync("native", since, ct).ConfigureAwait(false);
        Assert.True(repeat.Ok, repeat.Error);
        Assert.Equal(4, panel.Requests);
        var changes = new List<SubscriptionOutcome>();
        await service.WatchLinkedChangesAsync(_ => Task.FromResult(true), RecordAsync, ct).ConfigureAwait(false);
        Assert.Equal(0, panel.Heads);
        Assert.Equal(1, panel.NotModified);
        Assert.False(panel.ChangedDevice);
        var earlier = saved with { CheckedAt = since.AddMinutes(-1) };
        var manual = await refresher.RefreshAsync(earlier, ct).ConfigureAwait(false);
        Assert.True(manual.Ok, manual.Error);
        Assert.Equal(0, manual.Updated);
        var mixed = await service.AddAsync([NativeUrl, "mixed"], ct).ConfigureAwait(false);
        Assert.True(mixed.Ack.Ok, mixed.Ack.Message);
        Assert.Equal(2, mixed.Added);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var single = Assert.Single(subscriptions);
        Assert.False(single.FromHello);
        Assert.Equal(NativeUrl, single.Url);
        Assert.Equal(3, _library.Names.Count);
        Assert.False(panel.ChangedDevice);
        await service.WatchLinkedChangesAsync(_ => Task.FromResult(true), RecordAsync, ct).ConfigureAwait(false);
        Assert.Equal(1, panel.Heads);
        Assert.Equal(2, panel.NotModified);
        Assert.Empty(changes);
        panel.SouthLinks = Other.Replace("three.example", "changed.example", StringComparison.Ordinal);
        await service.WatchLinkedChangesAsync(_ => Task.FromResult(true), RecordAsync, ct).ConfigureAwait(false);
        Assert.Equal(2, panel.Heads);
        var change = Assert.Single(changes);
        Assert.Equal(1, change.Updated);
        Assert.False(panel.ChangedDevice);

        Task RecordAsync(SubscriptionOutcome update)
        {
            changes.Add(update);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task MissingMemberIsRetainedWithoutPermissionsAndReturnsToTheSameCard()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var before = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var retained = before.Single(member => member.MemberId == South);
        var profile = retained.Profile! with { Issuer = "issuer", SourceId = "source", Allowed = "old" };
        var bound = retained with { Profile = profile };
        await _store.SaveSubscriptionMemberAsync(bound, ct).ConfigureAwait(false);
        panel.Fault = "missing";
        var update = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        Assert.Equal(1, update.Gone);
        Assert.Empty(update.Dropped);
        Assert.Empty(_library.Dropped);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var absent = members.Single(member => member.MemberId == South);
        Assert.False(absent.Present);
        Assert.Empty(absent.Variants);
        Assert.Empty(absent.Issuer);
        Assert.Empty(absent.Profile!.Allowed);
        var actual = _library.Text(retained.ConfigName);
        Assert.Equal(Other, actual);
        panel.Fault = string.Empty;
        panel.SouthLinks = Other.Replace("three.example", "back.example", StringComparison.Ordinal);
        var restored = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(restored.Ack.Ok, restored.Ack.Message);
        Assert.Equal(0, restored.Added);
        Assert.Equal(1, restored.Updated);
        var returned = _library.Text(retained.ConfigName);
        Assert.Equal(panel.SouthLinks, returned);
        Assert.Equal(3, _library.Names.Count);
    }

    [Fact]
    public async Task ChangedLocalProfileIsNeverOverwrittenByAnUnrelatedSnapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var import = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(import.Ack.Ok, import.Ack.Message);
        var local = Other.Replace("three.example", "personal.example", StringComparison.Ordinal);
        await _library.EditAsync("South", local, ct).ConfigureAwait(false);
        panel.NorthLinks = Alternate;
        panel.SouthLinks = Other.Replace("three.example", "changed.example", StringComparison.Ordinal);
        var update = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.False(update.Ack.Ok);
        var north = _library.Text("North");
        var south = _library.Text("South");
        Assert.Equal(Vless, north);
        Assert.Equal(local, south);
    }

    [Fact]
    public async Task NativeSubscriptionPreviewChecksBaseBeforeApplying()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new CatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var add = await service.AddAsync([NativeXrayUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(add.Ack.Ok, add.Ack.Message);
        Assert.Equal(2, add.Added);
        panel.NorthLinks = Alternate;
        var check = await service.CheckAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(check.Ack.Ok, check.Ack.Message);
        var pending = await ConfigurationUpdates.ReadAsync(_store, "North", ct).ConfigureAwait(false);
        Assert.NotNull(pending);
        var checkedAgain = await service.CheckForConfigAsync("North", ct).ConfigureAwait(false);
        Assert.True(checkedAgain.Ack.Ok, checkedAgain.Ack.Message);
        var untouched = _library.Text("North");
        Assert.Equal(Vless, untouched);
        var apply = await service.ApplyAsync(["North", pending.Revision, pending.BaseRevision], ct).ConfigureAwait(false);
        Assert.True(apply.Ack.Ok, apply.Ack.Message);
        Assert.Equal(1, apply.Updated);
        Assert.Equal(Alternate, _library.Text("North"));
    }

    private static string HashText(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        return SubscriptionCodec.Digest(bytes);
    }

    private sealed class CatalogHandler : HttpMessageHandler
    {
        private string? _device;
        public ProfilePolicy? NorthPolicy { get; set; }
        public bool RequestedSettings { get; private set; }
        public bool ClientOnly { get; private set; }
        public string NorthName { get; set; } = "North";
        public string NorthLinks { get; set; } = Vless + "\n" + Alternate;
        public string SouthLinks { get; set; } = Other;
        public string Fault { get; set; } = string.Empty;
        public string Revision => HashText(Flat())[..32];
        public bool Escaped { get; private set; }
        public bool SawDevice => !string.IsNullOrEmpty(_device);
        public bool ChangedDevice { get; private set; }
        public int Requests { get; private set; }
        public int Heads { get; private set; }
        public int NotModified { get; private set; }

        private string Flat()
        {
            var text = NorthLinks + "\n" + SouthLinks;
            var bytes = Encoding.UTF8.GetBytes(text);
            return Convert.ToBase64String(bytes);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (request.Method == HttpMethod.Head)
            {
                Heads++;
            }

            var uri = request.RequestUri!;
            var mixed = uri.AbsoluteUri == NativeUrl || uri.AbsoluteUri == NativeUrl + "&routing=v1";
            if (mixed)
            {
                ClientOnly = request.Headers.TryGetValues("X-AmneziaGeo-Client", out var clients)
                    && clients.Single() == "1" && !request.Headers.Contains("X-AmneziaGeo-Connect");
                RequestedSettings = request.Headers.TryGetValues(ProfilePolicy.Header, out var values)
                    && values.Single() == "v1";
            }

            Escaped |= uri.Host != "panel.example";
            var device = request.Headers.TryGetValues("X-Hwid", out var headers) ? headers.Single() : string.Empty;
            _device ??= device;
            ChangedDevice |= _device != device;
            var config = Config("office");
            var vpn = Link(config);
            var id = uri.Segments[^1];
            var content = id switch
            {
                "71" => vpn,
                North => NorthLinks,
                South => Fault == "corrupt" ? "broken" : SouthLinks,
                _ when uri.AbsoluteUri == NativeXrayUrl => Flat(),
                _ when mixed => Manifest(vpn),
                _ => throw new InvalidOperationException("unexpected-request"),
            };

            var tag = HashText(content);
            if (id == "id")
            {
                tag = tag[..32];
            }
            var quoted = $"\"{tag}\"";
            var conditional = request.Headers.IfNoneMatch.Any(one => one.Tag == quoted);
            if (conditional)
            {
                NotModified++;
            }

            var status = conditional ? HttpStatusCode.NotModified
                : Fault == "partial" && id == South ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status)
            {
                Content = new StringContent(content, Encoding.UTF8, "text/plain"),
            };
            var marker = Fault == "marker" ? "2" : "1";
            response.Headers.TryAddWithoutValidation(SubscriptionCodec.MarkHeader, marker);
            var weak = Fault == "weak";
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(quoted, weak);
            return Task.FromResult(response);
        }

        private string Manifest(string vpn)
        {
            var north = HashText(NorthLinks);
            var south = Fault == "hash" ? new string('a', 64) : HashText(SouthLinks);
            var address = Fault == "origin" ? "https://other.example/" + North : $"/prefix/feed/id/{North}";
            var awg = HashText(vpn);
            var standard = new { id = North, name = NorthName, protocol = "xray", revision = north, url = address };
            var northItem = (object)standard;
            if (NorthPolicy is not null && RequestedSettings)
            {
                var policy = JsonSerializer.SerializeToElement(NorthPolicy, JsonSerializerOptions.Web);
                northItem = new { standard.id, standard.name, standard.protocol, standard.revision, standard.url, clientSettings = policy };
            }

            var items = new object[]
            {
                new { id = "71", name = "Office", protocol = "awg", revision = awg, url = "/prefix/feed/id/71?format=mixed" },
                northItem,
                new { id = South, name = "South", protocol = "xray", revision = south, url = $"/prefix/feed/id/{South}" },
            };
            if (Fault == "missing")
            {
                items = items[..2];
            }

            var body = new { format = 1, items };
            return JsonSerializer.Serialize(body);
        }
    }
}
#pragma warning restore xUnit1030
