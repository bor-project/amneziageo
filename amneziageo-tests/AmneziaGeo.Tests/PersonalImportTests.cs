using System.Net;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData("file", HttpStatusCode.NotFound)]
    [InlineData("file", HttpStatusCode.Conflict)]
    [InlineData("routes", HttpStatusCode.NotFound)]
    [InlineData("routes", HttpStatusCode.Conflict)]
    [InlineData("routes", HttpStatusCode.ServiceUnavailable)]
    [InlineData("file", HttpStatusCode.ServiceUnavailable)]
    [InlineData("applied", HttpStatusCode.PreconditionFailed)]
    public async Task PersonalImportFollowsChangedIndexThroughPendingProfile(
        string step,
        HttpStatusCode status)
    {
        await CheckPersonalImportAsync(step, status, repeatPending: false).ConfigureAwait(false);
    }

    [Fact]
    public async Task PersonalImportRechecksPendingAfterNotModifiedOnStaleConfirmation()
    {
        await CheckPersonalImportAsync("applied", HttpStatusCode.PreconditionFailed, repeatPending: true).ConfigureAwait(false);
    }

    private async Task CheckPersonalImportAsync(
        string step,
        HttpStatusCode status,
        bool repeatPending)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Version = 2 };
        var first = RouteSamples.Build();
        var next = RouteSamples.Build("192.0.2.0/24", 2);
        panel.Xray.Routes = first;
        panel.Xray.Compact = true;
        var endpoint = new Uri(panel.Endpoint);
        var root = endpoint.AbsolutePath;
        var stale = step switch
        {
            "file" => panel.Xray.Path(root),
            "routes" => $"{root}/{panel.Xray.Id:D}/{panel.Xray.Generation}/{first.Revision}/routes",
            "applied" => root + "/applied",
            _ => throw new ArgumentOutOfRangeException(nameof(step)),
        };
        var expected = repeatPending ? new[] { 2L, 3L, 3L, 4L } : new[] { 2L, 3L, 4L };
        var currentFile = repeatPending ? Vless : Alternate;
        var versions = new List<long>();
        panel.BeforeRequest = ChangePublication;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);

        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);

        Assert.True(result.Ack.Ok, result.Ack.Message);
        Assert.Equal(2, result.Added);
        Assert.Equal(expected, versions);
        var unchanged = repeatPending ? 1 : 0;
        Assert.Equal(unchanged, panel.NotModified);
        var downloads = step == "applied" && !repeatPending ? 2 : 1;
        Assert.Equal(downloads, panel.Xray.Requests);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(1, panel.Awg.Requests);
        var reported = Assert.Single(panel.Reports);
        Assert.Equal(4, reported);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var saved = Assert.Single(subscriptions);
        Assert.NotNull(saved.Personal);
        Assert.Equal(4, saved.Personal.Version);
        Assert.Equal(4, saved.Personal.AppliedVersion);
        Assert.Equal(4, saved.Personal.ReportedVersion);
        Assert.False(saved.Personal.Retry);
        Assert.Empty(saved.LastError);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.Equal(2, members.Count);
        Assert.Equal(2, _library.Names.Count);
        Assert.Contains("Office", _library.Names);
        var north = _library.Text("North");
        Assert.Equal(currentFile, north);
        var offer = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(next.Revision, offer.Routes?.Revision);

        HttpStatusCode? ChangePublication(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (panel.Version == 2 && path == stale)
            {
                panel.Version = 3;
                panel.Xray.Pending = true;
                panel.Xray.Routes = null;
                return status;
            }

            if (path == root && request.Method == HttpMethod.Get)
            {
                if (panel.Version == 3 && versions.Count == expected.Length - 1)
                {
                    panel.Version = 4;
                    panel.Xray.Pending = false;
                    panel.Xray.File = currentFile;
                    panel.Xray.Routes = next;
                }

                versions.Add(panel.Version);
                Assert.InRange(versions.Count, 1, expected.Length);
            }

            return null;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PersonalImportStopsWithoutANewerVerifiedIndex(bool invalidSignature)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Version = 2, InvalidSignatureVersion = 3 };
        var endpoint = new Uri(panel.Endpoint);
        var file = panel.Xray.Path(endpoint.AbsolutePath);
        var reads = 0;
        panel.BeforeRequest = DenyFile;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);

        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);

        Assert.False(result.Ack.Ok);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(0, panel.Xray.Requests);
        Assert.Empty(panel.Reports);
        var installed = Assert.Single(_library.Names);
        Assert.Equal("Office", installed);
        var saved = await Stored().ConfigureAwait(false);
        Assert.NotNull(saved.Personal);
        Assert.Equal(2, saved.Personal.Version);
        Assert.Equal(0, saved.Personal.AppliedVersion);
        Assert.Equal(0, saved.Personal.ReportedVersion);
        Assert.True(saved.Personal.Retry);
        Assert.InRange(reads, 2, 4);

        HttpStatusCode? DenyFile(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == endpoint.AbsolutePath && request.Method == HttpMethod.Get)
            {
                reads++;
                Assert.InRange(reads, 1, 4);
            }

            if (path != file)
            {
                return null;
            }

            if (invalidSignature)
            {
                panel.Version = 3;
                panel.Xray.File = Alternate;
            }

            return HttpStatusCode.NotFound;
        }
    }
}
#pragma warning restore xUnit1030
