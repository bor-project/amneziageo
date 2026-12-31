using System.Net;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "Personal_Unavailable")]
    [InlineData(HttpStatusCode.Forbidden, "Personal_Unavailable")]
    [InlineData(HttpStatusCode.NotFound, "Personal_Unavailable")]
    [InlineData(HttpStatusCode.Conflict, "Personal_Unavailable")]
    [InlineData(HttpStatusCode.Gone, "Personal_Unavailable")]
    [InlineData(HttpStatusCode.TooManyRequests, "Personal_RetryLater")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "Personal_RetryLater")]
    [InlineData(HttpStatusCode.BadGateway, "Personal_RetryLater")]
    [InlineData(null, "Agent_SubscriptionConnectionInterrupted")]
    public async Task PersonalIndexRejectsImportWithoutDisclosingIdentity(HttpStatusCode? status, string key)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.BeforeRequest = _ => status ?? throw new HttpRequestException(panel.Invitation);
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);

        var result = await EnrollAsync(service, panel, ct).ConfigureAwait(false);

        var expected = IpcMessage.Key(key);
        Assert.False(result.Ack.Ok);
        Assert.False(result.Ack.SubscriptionSaved);
        Assert.Equal(expected, result.Ack.Message);
        Assert.Equal(1, panel.Registrations);
        Assert.Empty(_library.Names);
        var records = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(records);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.NotFound, SubscriptionEntry.PersonalUnavailable)]
    [InlineData(HttpStatusCode.Conflict, HttpStatusCode.Conflict, SubscriptionEntry.PersonalUnavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests, SubscriptionEntry.PersonalRetryLater)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, SubscriptionEntry.PersonalRetryLater)]
    [InlineData(HttpStatusCode.ServiceUnavailable, HttpStatusCode.NotFound, SubscriptionEntry.PersonalRetryLater)]
    [InlineData(HttpStatusCode.NotFound, HttpStatusCode.TooManyRequests, SubscriptionEntry.PersonalRetryLater)]
    [InlineData(HttpStatusCode.NotFound, null, SubscriptionEntry.PersonalUnavailable)]
    [InlineData(null, HttpStatusCode.Conflict, SubscriptionEntry.PersonalUnavailable)]
    [InlineData(null, null, SubscriptionEntry.ConnectionInterrupted)]
    public async Task PersonalIndexReportsFailureAfterAllMirrors(
        HttpStatusCode? issuer,
        HttpStatusCode? mirror,
        string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { OfferMirror = true, Usage = sample => sample };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var before = await Stored().ConfigureAwait(false);
        var hosts = new List<string>();
        panel.BeforeRequest = request =>
        {
            var host = request.RequestUri!.Host;
            hosts.Add(host);
            var status = host == "issuer.example" ? issuer : mirror;
            return status ?? throw new HttpRequestException(panel.Invitation);
        };

        var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);

        var expected = SubscriptionEntry.ErrorMessage(reason);
        var addresses = new[] { "issuer.example", "mirror.example" };
        Assert.Equal(addresses, hosts);
        Assert.False(result.Ack.Ok);
        Assert.Equal(expected, result.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(reason, saved.LastError);
        Assert.Equal(before.Personal!.Envelope, saved.Personal!.Envelope);
        Assert.True(saved.Personal.Retry);
        Assert.Equal(2, _library.Names.Count);
        Assert.Equal(1, panel.Registrations);
        var entry = await UsageEntryAsync(service, ct).ConfigureAwait(false);
        Assert.True(entry.Usage!.Stale);

        panel.BeforeRequest = null;
        var retry = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(retry.Ack.Ok, retry.Ack.Message);
        var restored = await Stored().ConfigureAwait(false);
        Assert.Empty(restored.LastError);
        Assert.Equal(1, panel.Registrations);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task PersonalIndexAcceptsVerifiedMirrorAfterHttpError(HttpStatusCode status)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel { OfferMirror = true };
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        panel.BeforeRequest = request => request.RequestUri!.Host == "issuer.example" ? status : null;
        panel.Version++;

        var result = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);

        Assert.True(result.Ack.Ok, result.Ack.Message);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(panel.Version, saved.Personal!.ReportedVersion);
        Assert.Empty(saved.LastError);
        Assert.Equal(1, panel.Registrations);
    }

    [Theory]
    [InlineData(SubscriptionEntry.PersonalUnavailable, "Personal_Unavailable", "администратор", "administrator")]
    [InlineData(SubscriptionEntry.PersonalRetryLater, "Personal_RetryLater", "позже", "later")]
    public void PersonalIndexExplainsServerErrorsInBothLanguages(
        string reason,
        string key,
        string russian,
        string english)
    {
        var message = SubscriptionEntry.ErrorMessage(reason);
        var expected = IpcMessage.Key(key);
        var ru = Loc.GetIn("ru", key);
        var en = Loc.GetIn("en", key);
        var card = SubscriptionWords.Error(reason);
        var translated = Loc.Instance.Get(key);
        Assert.Equal(expected, message);
        Assert.Equal(translated, card);
        Assert.Contains(russian, ru, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(english, en, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("интернет", ru, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("internet", en, StringComparison.OrdinalIgnoreCase);
    }
}
#pragma warning restore xUnit1030
