using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task MirroredChangesApplyBothMembersOnceAndResumeFromEachDigest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var primary = source.Catalog(2, "one");
        var first = WithSecondMirror(primary);
        var second = source.Catalog(3, "two") with { Nodes = first.Nodes };
        await RememberAsync(source, first, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, second, "two", ct).ConfigureAwait(false);
        var profiles = new Dictionary<long, LinkedProfile>
        {
            [first.Member] = source.Response(first, "one", advance: 10),
            [second.Member] = source.Response(second, "two", advance: 20),
        };
        var mirrors = new ChangeMirrors
        {
            Catalog = first,
            Reply = (member, eventOnly) => eventOnly ? profiles[member].Proof! : profiles[member],
        };
        using var client = new HttpClient(mirrors);
        using var http = NotificationHttp(client);
        var service = new SubscriptionService(http, _store, _library);
        var before = Assert.Single(await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false));
        var applied = new List<SubscriptionOutcome>();
        await service.WatchLinkedChangesAsync(Enabled, Applied, ct).ConfigureAwait(false);
        var result = Assert.Single(applied);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        Assert.Equal(2, result.Updated);
        var after = Assert.Single(await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false));
        Assert.Equal(before.CheckedAt, after.CheckedAt);
        Assert.Equal(before.Revision, after.Revision);
        Assert.NotNull(after.LinkedAppliedAt);
        var listed = await service.ListAsync(ct).ConfigureAwait(false);
        var entries = JsonSerializer.Deserialize<List<SubscriptionEntry>>(listed.Message, IpcJson.Options);
        var entry = Assert.Single(entries!);
        Assert.Equal(after.LinkedAppliedAt.Value.ToUnixTimeSeconds(), entry.CheckedAt);
        var changed = result.Rewritten.Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["one", "two"], changed);
        Assert.Equal(4, mirrors.Notices.Count);
        var empty = new string('0', 64);
        var startingTag = $"\"{empty}\"";
        Assert.All(mirrors.Notices, item => Assert.Equal(startingTag, item.Tag));
        var reads = mirrors.Reads.Count;
        Assert.Contains(first.Member, mirrors.Reads);
        Assert.Contains(second.Member, mirrors.Reads);
        mirrors.Notices.Clear();

        await service.WatchLinkedChangesAsync(Enabled, Applied, ct).ConfigureAwait(false);

        Assert.Single(applied);
        Assert.Equal(reads, mirrors.Reads.Count);
        Assert.Equal(4, mirrors.Notices.Count);
        foreach (var (member, profile) in profiles)
        {
            var stamp = LinkedProfileReader.Verify<ProfileStamp>(profile.Proof!, first);
            Assert.NotNull(stamp);
            var expected = $"\"{stamp.Digest}\"";
            foreach (var node in first.Nodes)
            {
                var poll = (node.Host, member, expected);
                Assert.Contains(poll, mirrors.Notices);
            }

            var name = member == first.Member ? "one" : "two";
            var text = _library.Text(name);
            var endpoint = $"Endpoint = {profile.Host}:{profile.Port}";
            Assert.Contains(endpoint, text);
            var key = ClientKey(name);
            var privateKey = "PrivateKey = " + key;
            Assert.Contains(privateKey, text);
            var pskName = "psk-" + name;
            var psk = ClientKey(pskName);
            var sharedKey = "PresharedKey = " + psk;
            Assert.Contains(sharedKey, text);
        }

        var accepted = _library.Text("one");
        profiles[first.Member] = source.Response(first, "one", advance: 5, port: 444);
        await service.WatchLinkedChangesAsync(Enabled, Applied, ct).ConfigureAwait(false);
        var afterReplay = _library.Text("one");
        Assert.Equal(accepted, afterReplay);
        Assert.Single(applied);
        Assert.Equal(reads, mirrors.Reads.Count);

        static Task<bool> Enabled(CancellationToken _) => Task.FromResult(true);

        Task Applied(SubscriptionOutcome value)
        {
            var subscription = Fresh();
            Assert.Equal(subscription.Name, value.Name);
            applied.Add(value);
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("unsigned-notice")]
    [InlineData("old-notice")]
    [InlineData("unsigned-profile")]
    [InlineData("old-profile")]
    [InlineData("conflicting-digest")]
    public async Task MirroredChangesRejectUnverifiedOrOlderRevisions(string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var initial = _library.Text("one");
        var generation = ServerOfferStore.CacheGeneration(_store, "one");
        var current = source.Response(nodes, "one", advance: 10);
        var notice = fault switch
        {
            "unsigned-notice" => current.Proof! with { Signature = string.Empty },
            "old-notice" => source.Response(nodes, "one", advance: -1).Proof!,
            _ => current.Proof!,
        };
        var profile = fault switch
        {
            "unsigned-profile" => current with { Proof = null },
            "old-profile" => source.Response(nodes, "one", advance: 9),
            "conflicting-digest" => source.Response(nodes, "one", advance: 10, port: 444),
            _ => current,
        };
        var mirrors = new ChangeMirrors
        {
            Catalog = nodes,
            Reply = (_, eventOnly) => eventOnly ? notice : profile,
        };
        using var client = new HttpClient(mirrors);
        using var http = NotificationHttp(client);
        var service = new SubscriptionService(http, _store, _library);
        await service.WatchLinkedChangesAsync(_ => Task.FromResult(true), UnexpectedChange, ct).ConfigureAwait(false);

        Assert.Single(mirrors.Notices);
        var expectedReads = fault.EndsWith("-notice", StringComparison.Ordinal) ? 0 : 1;
        Assert.Equal(expectedReads, mirrors.Reads.Count);
        var after = _library.Text("one");
        var afterGeneration = ServerOfferStore.CacheGeneration(_store, "one");
        Assert.Equal(initial, after);
        Assert.Equal(generation, afterGeneration);
    }

    [Theory]
    [InlineData("disabled-before-notice")]
    [InlineData("disabled-before-profile")]
    [InlineData("revoked")]
    [InlineData("cache-reset")]
    public async Task MirroredChangesCheckPermissionAgainAfterWaiting(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var initial = _library.Text("one");
        var profile = source.Response(nodes, "one");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enabled = true;
        var waitForNotice = reason != "disabled-before-profile";
        var mirrors = new ChangeMirrors
        {
            Catalog = nodes,
            Reply = (_, eventOnly) => eventOnly ? profile.Proof! : profile,
            BeforeReply = (eventOnly, token) =>
            {
                if (eventOnly != waitForNotice)
                {
                    return Task.CompletedTask;
                }

                entered.TrySetResult();
                return resume.Task.WaitAsync(token);
            },
        };
        using var client = new HttpClient(mirrors);
        using var http = NotificationHttp(client);
        var service = new SubscriptionService(http, _store, _library);
        var pending = service.WatchLinkedChangesAsync(_ => Task.FromResult(enabled), UnexpectedChange, ct);
        var deadline = TimeSpan.FromSeconds(4);
        try
        {
            await entered.Task.WaitAsync(deadline, ct).ConfigureAwait(false);
            if (reason == "cache-reset")
            {
                await ServerOfferStore.ResetAsync(_store, "one", ct).ConfigureAwait(false);
            }
            else if (reason == "revoked")
            {
                var withdrawn = nodes with { Nodes = [], Revision = nodes.Revision + 1 };
                var offer = source.Offer(withdrawn);
                var target = ConfigServices.Target(initial)!;
                await ServerOfferStore.WriteAsync(_store, "one", target, offer, source.Now, ct).ConfigureAwait(false);
            }
            else
            {
                enabled = false;
            }
        }
        finally
        {
            resume.TrySetResult();
        }

        await pending.WaitAsync(deadline, ct).ConfigureAwait(false);
        var expectedReads = waitForNotice ? 0 : 1;
        Assert.Equal(expectedReads, mirrors.Reads.Count);
        var after = _library.Text("one");
        Assert.Equal(initial, after);
    }

    private static Task UnexpectedChange(SubscriptionOutcome result) =>
        throw new InvalidOperationException("An unauthorized subscription change was applied");

    private static GeoHttp NotificationHttp(HttpClient client) =>
        new(client, NullLogger<GeoHttp>.Instance) { SubscriptionTransport = client, ProfileTransport = client };

    private sealed class ChangeMirrors : HttpMessageHandler
    {
        internal required LinkedNodes Catalog { get; init; }
        internal required Func<long, bool, object> Reply { get; init; }
        internal Func<bool, CancellationToken, Task>? BeforeReply { get; init; }
        internal ConcurrentQueue<(string Host, long Member, string Tag)> Notices { get; } = new();
        internal ConcurrentQueue<long> Reads { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (request.Method == HttpMethod.Head)
            {
                var original = Fresh();
                Assert.Equal(original.Url, uri.AbsoluteUri);
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            var pass = JsonSerializer.Deserialize<SignedProfileData>(body, Wire);
            Assert.NotNull(pass);
            var ticket = LinkedProfileReader.Verify<ProfilePass>(pass, Catalog);
            Assert.NotNull(ticket);
            var eventOnly = uri.AbsolutePath.EndsWith("/changes", StringComparison.Ordinal);
            var endpoint = ticket.Address + (eventOnly ? "/changes" : "/current");
            Assert.Equal(endpoint, uri.AbsoluteUri);
            if (eventOnly)
            {
                var validator = Assert.Single(request.Headers.IfNoneMatch);
                var poll = (uri.Host, ticket.Member, validator.Tag);
                Notices.Enqueue(poll);
            }
            else
            {
                Assert.Empty(request.Headers.IfNoneMatch);
                Reads.Enqueue(ticket.Member);
            }

            if (BeforeReply is not null)
            {
                await BeforeReply(eventOnly, ct).ConfigureAwait(false);
            }

            var data = Reply(ticket.Member, eventOnly);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Wire);
            var content = new ByteArrayContent(bytes);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
    }
}
