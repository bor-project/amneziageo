using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task FullNoticeRestoresMissingProfilesOnce()
    {
        var config = Config("one");
        using var feed = new NoticeFeed { Content = Body(config) };
        var subscription = Fresh() with { Revision = feed.Revision };
        await _store.SaveSubscriptionAsync(subscription).ConfigureAwait(false);
        var results = new List<SubscriptionOutcome>();
        await ReceiveFullAsync(feed, results).ConfigureAwait(false);
        await ReceiveFullAsync(feed, results).ConfigureAwait(false);

        var outcome = Assert.Single(results);
        Assert.Equal(1, outcome.Added);
        Assert.Equal(1, feed.Downloads);
        Assert.Equal(2, feed.Checks);
        Assert.Equal(["one"], _library.Names);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Equal(feed.Revision, saved.Revision);
    }

    [Fact]
    public async Task FullNoticeKeepsAbsentMembersAndReplacesOnlyChangedProfiles()
    {
        var one = Config("one");
        var two = Config("two");
        _feed.Body = Body(one, two);
        var subscription = Fresh();
        await _refresher.RefreshAsync(subscription, default).ConfigureAwait(false);
        var previous = _library.Text("two");
        var changed = Config("one", "other.example.net:30000");
        var three = Config("three");
        using var feed = new NoticeFeed { Content = Body(changed, three) };
        var results = new List<SubscriptionOutcome>();
        await ReceiveFullAsync(feed, results).ConfigureAwait(false);

        var outcome = Assert.Single(results);
        Assert.Equal(1, outcome.Added);
        Assert.Equal(["one"], outcome.Rewritten);
        Assert.Equal(["one", "two", "three"], _library.Names);
        var current = _library.Text("one");
        var kept = _library.Text("two");
        Assert.Contains("other.example.net:30000", current);
        Assert.Equal(previous, kept);
        Assert.Empty(_library.Dropped);
    }

    [Theory]
    [InlineData("unmarked")]
    [InlineData("weak")]
    [InlineData("changed")]
    [InlineData("disabled")]
    [InlineData("disabled-during-read")]
    [InlineData("expired")]
    [InlineData("partial")]
    public async Task FullNoticeRejectsUnverifiedOrUnwantedChanges(string scenario)
    {
        var subscription = Fresh();
        if (scenario == "expired")
        {
            subscription = subscription with { Expires = DateTimeOffset.UtcNow.AddMinutes(-1) };
        }

        await _store.SaveSubscriptionAsync(subscription).ConfigureAwait(false);
        var config = Config("one");
        using var feed = new NoticeFeed { Content = Body(config), Scenario = scenario };
        var results = new List<SubscriptionOutcome>();
        await ReceiveFullAsync(feed, results).ConfigureAwait(false);

        Assert.Empty(results);
        Assert.Empty(_library.Names);
        var expected = scenario is "changed" or "disabled-during-read" or "partial" ? 1 : 0;
        Assert.Equal(expected, feed.Downloads);
        var saved = await Stored().ConfigureAwait(false);
        Assert.Empty(saved.Revision);
    }

    [Fact]
    public async Task FullNoticeDoesNotReplaceAProfileEditedDuringDownload()
    {
        var one = Config("one");
        _feed.Body = Body(one);
        var subscription = Fresh();
        await _refresher.RefreshAsync(subscription, default).ConfigureAwait(false);

        var edit = Config("one", "local.example.net:30001");
        var offered = Config("one", "other.example.net:30000");
        using var feed = new NoticeFeed { Content = Body(offered) };
        feed.DuringDownload = () => _library.EditAsync("one", edit, default);
        var results = new List<SubscriptionOutcome>();
        await ReceiveFullAsync(feed, results).ConfigureAwait(false);

        Assert.Empty(results);
        var saved = _library.Text("one");
        Assert.Equal(edit, saved);
    }

    private async Task ReceiveFullAsync(NoticeFeed feed, List<SubscriptionOutcome> results)
    {
        using var client = new HttpClient(feed, false);
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance) { SubscriptionTransport = client };
        var service = new SubscriptionService(http, _store, _library);
        await service.WatchLinkedChangesAsync(_ => Task.FromResult(feed.Enabled), outcome =>
        {
            results.Add(outcome);
            return Task.CompletedTask;
        }, default).ConfigureAwait(false);
    }

    private sealed class NoticeFeed : HttpMessageHandler
    {
        public required string Content { get; init; }
        public string Scenario { get; init; } = "";
        public Func<Task>? DuringDownload { get; set; }
        public bool Enabled => Scenario != "disabled" && (Scenario != "disabled-during-read" || Downloads == 0);
        public int Checks { get; private set; }
        public int Downloads { get; private set; }

        public string Revision
        {
            get
            {
                var bytes = Encoding.UTF8.GetBytes(Content);
                var hash = SHA256.HashData(bytes);
                return Convert.ToHexStringLower(hash)[..32];
            }
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var tag = $"\"{Revision}\"";
            var checking = request.Method == HttpMethod.Head;
            if (checking)
            {
                Checks++;
                var known = Assert.Single(request.Headers.IfNoneMatch);
                if (known.Tag == tag)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotModified);
                }
            }
            else
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Downloads++;
                if (DuringDownload is not null)
                {
                    await DuringDownload().ConfigureAwait(false);
                }
            }

            var partial = !checking && Scenario == "partial";
            var status = partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
            var response = new HttpResponseMessage(status);
            if (Scenario != "unmarked")
            {
                response.Headers.TryAddWithoutValidation(SubscriptionCodec.MarkHeader, "1");
            }

            response.Headers.ETag = new(tag, Scenario == "weak");
            if (!checking)
            {
                var text = Scenario == "changed" ? Content + "\n" : Content;
                response.Content = new StringContent(text);
            }

            return response;
        }
    }
}
