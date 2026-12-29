using System.Net;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData("revoked", false, false)]
    [InlineData("revoked", true, false)]
    [InlineData("revoked", false, true)]
    [InlineData("blocked", false, false)]
    [InlineData("blocked", true, false)]
    [InlineData("blocked", false, true)]
    public async Task PersonalMirrorConfirmsWithdrawalAfterRestart(
        string state,
        bool offline,
        bool loseReport)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var reopened = await MoveToPersonalMirrorAsync(panel, http, offline, ct).ConfigureAwait(false);
        var prior = await Stored().ConfigureAwait(false);
        Assert.NotEmpty(prior.Personal!.UsageEnvelope);

        panel.Version = 3;
        panel.State = state;
        panel.Awg.Withdrawn = 1;
        panel.Xray.Withdrawn = 1;
        panel.LoseReport = loseReport;
        var result = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.Empty(_library.Names);
        var members = await _store.ListSubscriptionMembersAsync(PersonalName, ct).ConfigureAwait(false);
        Assert.DoesNotContain(members, member => member.Present);
        var reports = new[] { 1L, 2L, 3L };
        Assert.Equal(reports, panel.Reports);
        if (loseReport)
        {
            Assert.False(result.Ack.Ok);
            var held = await Stored().ConfigureAwait(false);
            Assert.Equal(3, held.Personal!.AppliedVersion);
            Assert.Equal(2, held.Personal.ReportedVersion);
            Assert.True(held.Personal.Retry);
            Assert.Empty(held.Personal.UsageEnvelope);
            Assert.NotNull(held.Personal.PendingConfirmation);
            Assert.Equal(prior.Personal.Envelope, held.Personal.PendingConfirmation.AuthorizationEnvelope);
            panel.LoseReport = false;
            panel.BeforeRequest = request =>
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                Assert.Equal("mirror.example", request.RequestUri!.Host);
                return null;
            };
            reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
            result = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
            var attempts = new[] { 1L, 2L, 3L, 3L };
            Assert.Equal(attempts, panel.Reports);
        }

        Assert.True(result.Ack.Ok, result.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(state, saved.Personal!.State);
        Assert.Equal(3, saved.Personal.AppliedVersion);
        Assert.Equal(3, saved.Personal.ReportedVersion);
        Assert.False(saved.Personal.Retry);
        Assert.Null(saved.Personal.PendingConfirmation);
        Assert.Empty(saved.Personal.UsageEnvelope);
        var entry = await UsageEntryAsync(reopened, ct).ConfigureAwait(false);
        Assert.Null(entry.Usage);
        Assert.Equal(state, entry.State);
        Assert.Equal(1, panel.Registrations);
        Assert.Equal(1, panel.Awg.Requests);
        Assert.Equal(2, panel.Xray.Requests);
        Assert.Equal(0, panel.SecondMirrorRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PersonalMirrorRejectsInvalidConfirmationBeforeSending(bool changeAddress)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var reopened = await MoveToPersonalMirrorAsync(panel, http, false, ct).ConfigureAwait(false);
        panel.Version = 3;
        panel.State = "revoked";
        panel.Awg.Withdrawn = 1;
        panel.Xray.Withdrawn = 1;
        panel.LoseReport = true;
        var failed = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        var held = await Stored().ConfigureAwait(false);
        var pending = held.Personal!.PendingConfirmation;
        Assert.NotNull(pending);
        var unlisted = pending.Endpoint.Replace("mirror.example", "second.example", StringComparison.Ordinal);
        var envelope = pending.AuthorizationEnvelope;
        var replacement = envelope[^5] == 'M' ? 'N' : 'M';
        var altered = envelope[..^5] + replacement + envelope[^4..];
        var forged = changeAddress
            ? pending with { Endpoint = unlisted }
            : pending with { AuthorizationEnvelope = altered };
        var data = held.Personal with { PendingConfirmation = forged };
        var modified = held with { Personal = data };
        await _store.SaveSubscriptionAsync(modified, ct).ConfigureAwait(false);

        panel.LoseReport = false;
        var requests = 0;
        panel.BeforeRequest = _ =>
        {
            requests++;
            return null;
        };
        var restarted = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var result = await restarted.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        Assert.Equal(0, requests);
        Assert.Equal(0, panel.SecondMirrorRequests);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(2, saved.Personal!.ReportedVersion);
        Assert.Empty(_library.Names);
    }

    [Fact]
    public async Task PersonalMirrorRejectsAdditionalAddressFromInvalidIndexAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var reopened = await MoveToPersonalMirrorAsync(panel, http, false, ct).ConfigureAwait(false);
        panel.Version = 3;
        panel.OfferSecondMirror = true;
        panel.InvalidSignatureVersion = 3;
        panel.Xray.File = Other;
        var rejected = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(rejected.Ack.Ok);

        panel.BeforeRequest = request => request.RequestUri!.Host == "second.example"
            ? null : HttpStatusCode.NotFound;
        var restarted = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var failed = await restarted.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(failed.Ack.Ok);
        Assert.Equal(0, panel.SecondMirrorRequests);
        var held = await Stored().ConfigureAwait(false);
        Assert.Equal(2, held.Personal!.Version);
        Assert.Equal(2, held.Personal.ReportedVersion);
        var current = _library.Text("North");
        Assert.Equal(Alternate, current);
    }

    [Fact]
    public async Task PersonalMirrorRemovedFromAllowedIndexCannotServeFilesOrReports()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var reopened = await MoveToPersonalMirrorAsync(panel, http, false, ct).ConfigureAwait(false);
        panel.Version = 3;
        panel.OriginRemoved = true;
        panel.OfferMirror = false;
        panel.Xray.File = Vless;
        var origin = new Uri(panel.Endpoint);
        panel.BeforeRequest = request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host != origin.Host)
            {
                Assert.Equal("mirror.example", uri.Host);
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(origin.AbsolutePath, uri.AbsolutePath);
            }

            return null;
        };
        var result = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        var current = _library.Text("North");
        Assert.Equal(Alternate, current);
        Assert.Equal(2, panel.Xray.Requests);
        var reports = new[] { 1L, 2L };
        Assert.Equal(reports, panel.Reports);
    }

    private async Task<SubscriptionService> MoveToPersonalMirrorAsync(
        PersonalPanel panel,
        GeoHttp http,
        bool offline,
        CancellationToken ct)
    {
        panel.AdvertiseOrigin = true;
        panel.OfferMirror = true;
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        Assert.Equal(2, _library.Names.Count);

        var origin = new Uri(panel.Endpoint);
        panel.BeforeRequest = request =>
        {
            var uri = request.RequestUri!;
            if (uri.Host == origin.Host)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(origin.AbsolutePath, uri.AbsolutePath);
                if (offline)
                {
                    throw new HttpRequestException("offline");
                }

                return HttpStatusCode.NotFound;
            }

            Assert.Equal("mirror.example", uri.Host);
            return null;
        };
        panel.Version = 2;
        panel.AdvertiseOrigin = false;
        panel.Xray.File = Alternate;
        var moved = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(moved.Ack.Ok, moved.Ack.Message);
        var current = _library.Text("North");
        Assert.Equal(Alternate, current);
        var reports = new[] { 1L, 2L };
        Assert.Equal(reports, panel.Reports);
        return await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
    }
}
#pragma warning restore xUnit1030
