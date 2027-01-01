using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task MixedRoutingRetriesPartsWithoutReplacingUnchangedFiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new RoutedCatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var before = await Stored().ConfigureAwait(false);
        var profiles = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var awg = Assert.Single(profiles, one => one.MemberId == "71");
        var firstRoutes = OfferedRoutes.Decode(awg.Profile!.RoutePayload);
        Assert.Equal("1.1.1.1", Assert.Single(firstRoutes!.Dns));
        Assert.Equal(2, panel.Files);
        Assert.Equal(1, panel.Routes);
        Assert.Equal(1, panel.Catalogs);

        panel.Dns = "9.9.9.9";
        panel.FailRoutes = true;
        var failed = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        var retained = await Stored().ConfigureAwait(false);
        Assert.Equal(before.Revision, retained.Revision);
        Assert.Equal(before.RoutingCatalogRevision, retained.RoutingCatalogRevision);
        Assert.Equal(2, panel.Files);

        panel.FailRoutes = false;
        var updated = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(updated.Ack.Ok, updated.Ack.Message);
        var after = await Stored().ConfigureAwait(false);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var member = Assert.Single(members, one => one.MemberId == "71");
        var routes = OfferedRoutes.Decode(member.Profile!.RoutePayload);
        Assert.Equal("9.9.9.9", Assert.Single(routes!.Dns));
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Equal(awg.Profile.FileRevision, member.Profile.FileRevision);
        Assert.Equal(2, panel.Files);
        Assert.Equal(1, panel.Catalogs);

        var refresher = new SubscriptionRefresher(http, _store, _library);
        var current = DateTimeOffset.UtcNow;
        var checkedResult = await refresher.AutoRefreshAsync("native", current, ct).ConfigureAwait(false);
        Assert.True(checkedResult.Ok, checkedResult.Error);
        Assert.Equal(1, panel.NotModified);
        Assert.Equal(after.Revision, (await Stored().ConfigureAwait(false)).Revision);

        panel.PublishPreset = true;
        var later = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(later.Ack.Ok, later.Ack.Message);
        var withPreset = await Stored().ConfigureAwait(false);
        Assert.NotEqual(after.RoutingCatalogRevision, withPreset.RoutingCatalogRevision);
        Assert.Contains("office", withPreset.RoutingCatalogPayload);
        var assigned = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var profile = Assert.Single(assigned, one => one.MemberId == "71").Profile!;
        Assert.Equal(member.Profile.RouteRevision, profile.RouteRevision);
        Assert.Equal("[\"office\"]", profile.PresetIds);
        Assert.True(profile.OnlyPresets);
        Assert.Equal(2, panel.Files);
        Assert.Equal(3, panel.Routes);
        Assert.Equal(2, panel.Catalogs);
    }

    [Fact]
    public async Task MixedFirstImportWaitsForRequiredRoutesAndCoalescesDuplicateImports()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new RoutedCatalogHandler { FailRoutes = true };
        using var http = SubscriptionHttp.For(panel);
        var refresher = new SubscriptionRefresher(http, _store, _library);
        var first = new Subscription("native", NativeUrl);
        var failed = await refresher.FirstReadAsync(first, null, ct).ConfigureAwait(false);
        Assert.False(failed.Ok);
        Assert.Equal(SubscriptionEntry.ConnectionInterrupted, failed.Error);
        Assert.Empty(_library.Names);
        Assert.Empty(await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false));

        panel.FailRoutes = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.RouteEntered = entered;
        panel.ReleaseRoutes = release.Task;
        var pending = refresher.FirstReadAsync(first, null, ct);
        await entered.Task.WaitAsync(ct).ConfigureAwait(false);
        var duplicate = first with { Name = "duplicate" };
        var concurrent = refresher.FirstReadAsync(duplicate, null, ct);
        Assert.Empty(_library.Names);
        Assert.False(concurrent.IsCompleted);
        release.SetResult();
        var imported = await pending.ConfigureAwait(false);
        var repeated = await concurrent.ConfigureAwait(false);
        Assert.True(imported.Ok, imported.Error);
        Assert.False(repeated.Ok);
        Assert.Equal(2, _library.Names.Count);
        Assert.Equal(first.Name, (await Stored().ConfigureAwait(false)).Name);
    }

    [Fact]
    public async Task MixedRouteRemovalRequiresAnAuthoritativeManifest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new RoutedCatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);

        panel.OmitRouting = true;
        var legacy = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.False(legacy.Ack.Ok);
        var keptMembers = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var kept = Assert.Single(keptMembers, one => one.MemberId == "71");
        Assert.Equal("ready", OfferedRoutes.Decode(kept.Profile!.RoutePayload)?.State);

        panel.OmitRouting = false;
        panel.RemoveRoutes = true;
        var removed = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(removed.Ack.Ok, removed.Ack.Message);
        var members = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var member = Assert.Single(members, one => one.MemberId == "71");
        Assert.Equal("removed", OfferedRoutes.Decode(member.Profile!.RoutePayload)?.State);
        Assert.Equal(string.Empty, member.Profile.RouteRevision);
        Assert.Equal(2, panel.Files);
        Assert.Equal(1, panel.Routes);
    }

    [Fact]
    public async Task MixedFirstImportReportsInterruptedCatalogWithoutRequestingAnotherLink()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new RoutedCatalogHandler { DisconnectCatalog = true };
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var parameters = new[] { NativeUrl, "native" };
        var failed = await service.AddAsync(parameters, ct).ConfigureAwait(false);
        var expected = IpcMessage.Key("Agent_SubscriptionConnectionInterrupted");
        Assert.False(failed.Ack.Ok);
        Assert.Equal(expected, failed.Ack.Message);
        Assert.Empty(_library.Names);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(subscriptions);

        panel.DisconnectCatalog = false;
        var retry = await service.AddAsync(parameters, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        Assert.Equal(2, retry.Added);
    }

    private sealed class RoutedCatalogHandler : HttpMessageHandler
    {
        private const string Root = "/prefix/feed/id";
        private const string Query = "?format=mixed&routing=v1";

        public string Dns { get; set; } = "1.1.1.1";
        public string? WireGuardConfig { get; init; }
        public bool FailRoutes { get; set; }
        public bool DisconnectCatalog { get; set; }
        public bool RemoveRoutes { get; set; }
        public bool PublishPreset { get; set; }
        public bool OmitRouting { get; set; }
        public TaskCompletionSource? RouteEntered { get; set; }
        public Task? ReleaseRoutes { get; set; }
        public int Files { get; private set; }
        public int Catalogs { get; private set; }
        public int Routes { get; private set; }
        public int NotModified { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("panel.example", uri.IdnHost);
            Assert.Contains("routing=v1", uri.Query);
            var config = WireGuardConfig ?? Config("office");
            var detached = config.Replace("AllowedIPs = 0.0.0.0/0, ::/0", OfferedRoutes.Marker, StringComparison.Ordinal);
            var awg = Link(detached);
            var catalogue = PublishPreset
                ? """{"presets":[{"id":"office","name":"Office","rules":["proxy|domain:office.example"],"full":false,"allUdp":false,"readOnly":true,"default":true}],"sources":{"items":[]}}"""
                : """{"presets":[],"sources":{"items":[]}}""";
            var dns = new[] { Dns };
            var route = JsonSerializer.Serialize(new { addresses = new[] { "192.0.2.0/24" }, dns, fakeDns = false, pools = Array.Empty<string>() });
            var routeRevision = HashText(route);
            var catalogRevision = HashText(catalogue);
            var content = string.Empty;
            if (uri.Query.Contains("&part=routes", StringComparison.Ordinal))
            {
                Routes++;
                RouteEntered?.TrySetResult();
                if (ReleaseRoutes is { } release)
                {
                    await release.WaitAsync(ct).ConfigureAwait(false);
                }

                if (FailRoutes)
                {
                    var failure = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return failure;
                }

                content = route;
            }
            else if (uri.Query.Contains("&part=catalog", StringComparison.Ordinal))
            {
                Catalogs++;
                if (DisconnectCatalog)
                {
                    throw new HttpRequestException("offline");
                }

                content = catalogue;
            }
            else if (uri.AbsolutePath == Root)
            {
                content = Manifest(awg, routeRevision, catalogRevision);
            }
            else
            {
                Files++;
                content = uri.AbsolutePath == Root + "/71" ? awg : Vless;
            }

            var revision = HashText(content);
            if (uri.AbsolutePath == Root && !uri.Query.Contains("&part=", StringComparison.Ordinal))
            {
                revision = revision[..32];
            }

            var tag = new EntityTagHeaderValue($"\"{revision}\"");
            var conditional = request.Headers.IfNoneMatch.Contains(tag);
            if (conditional)
            {
                NotModified++;
            }

            var response = new HttpResponseMessage(conditional ? HttpStatusCode.NotModified : HttpStatusCode.OK)
            {
                Content = new StringContent(conditional ? string.Empty : content, Encoding.UTF8, "application/json"),
            };
            response.Headers.TryAddWithoutValidation(SubscriptionCodec.MarkHeader, "1");
            response.Headers.ETag = tag;
            return response;
        }

        private string Manifest(string awg, string routesRevision, string catalogueRevision)
        {
            if (OmitRouting)
            {
                var old = new { id = "71", name = "Office", protocol = "awg", revision = HashText(awg), url = Root + "/71?format=mixed" };
                return JsonSerializer.Serialize(new { format = 1, items = new[] { old } });
            }

            var removed = new { state = "removed" };
            var routes = RemoveRoutes ? (object)removed : new
            {
                state = "ready", source = "subscription", revision = routesRevision,
                url = Root + "/71" + Query + "&part=routes&revision=" + routesRevision,
            };
            var presets = new { ids = Array.Empty<string>(), only = false };
            var assigned = new { ids = PublishPreset ? new[] { "office" } : presets.ids, only = PublishPreset };
            var items = new object[]
            {
                new { id = "71", name = "Office", protocol = "awg", revision = HashText(awg), url = Root + "/71" + Query, routes, presets = assigned },
                new { id = North, name = "North", protocol = "xray", revision = HashText(Vless), url = Root + "/" + North + Query, routes = removed, presets },
            };
            var catalog = new { revision = catalogueRevision, url = Root + Query + "&part=catalog&revision=" + catalogueRevision };
            return JsonSerializer.Serialize(new { format = 1, items, routingCatalog = catalog });
        }
    }
}
#pragma warning restore xUnit1030
