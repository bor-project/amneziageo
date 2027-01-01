using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    private sealed class PersonalNode
    {
        public Guid Id { get; } = Guid.NewGuid();
        public required Guid Server { get; set; }
        public string? LegacyMember { get; set; }
        public required string Protocol { get; init; }
        public required string Name { get; set; }
        public required string File { get; set; }
        public int? Priority { get; set; }
        public long Generation { get; set; } = 1;
        public bool Present { get; set; } = true;
        public bool Pending { get; set; }
        public long? Withdrawn { get; set; }
        public bool Fail { get; set; }
        public int Requests { get; set; }
        public bool Compact { get; set; }
        public OfferedRoutes? Routes { get; set; }
        public ProfilePolicy? Policy { get; set; }
        public int RouteRequests { get; set; }
        public bool CorruptRoutes { get; set; }

        public string Path(string root)
        {
            var revision = HashText(File);
            var generation = Generation.ToString(CultureInfo.InvariantCulture);
            return $"{root}/{Id:D}/{generation}/{revision}";
        }

        public PersonalItem Item(string root, int order)
        {
            var state = Pending ? "pending" : "ready";
            var name = Pending ? string.Empty : Name;
            var revision = Pending ? null : HashText(File);
            var url = Pending ? null : Path(root) + "?format=mixed";
            var policy = Policy is null ? default(JsonElement?) : JsonSerializer.SerializeToElement(Policy, JsonSerializerOptions.Web);
            return new PersonalItem(Id, Server, Protocol, Generation, order, Priority, state, name, revision, url)
            {
                ClientSettings = policy,
                LegacyMember = LegacyMember,
                Routes = Routes is null ? null : RouteSamples.Stamp(Routes, Compact),
            };
        }
    }

    private sealed class PersonalPanel : HttpMessageHandler
    {
        private const string IssuerHost = "issuer.example";
        private const string Alias = "mirror.example";
        private const string SecondAlias = "second.example";
        private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Dictionary<long, (byte[] Bytes, string Etag)> _snapshots = [];
        private readonly Guid _issuer = Guid.NewGuid();
        private readonly Guid _subscription = Guid.NewGuid();
        private readonly string _key;
        private readonly string _root;

        /// <summary>
        /// ctor
        /// </summary>
        public PersonalPanel()
        {
            var publicKey = _signer.ExportSubjectPublicKeyInfo();
            _key = Base64Url.EncodeToString(publicKey);
            _root = $"/sub/personal/{_subscription:D}";
            var bytes = RandomNumberGenerator.GetBytes(32);
            Token = Convert.ToHexStringLower(bytes);
            Endpoint = $"https://{IssuerHost}{_root}?format=mixed";
            Invitation = $"{Endpoint}#ag2.{_issuer:D}.{_key}.{Token}";
            var awg = Config("Office");
            var link = Link(awg);
            Awg = new PersonalNode { Server = _issuer, Name = "Office", Protocol = "awg", File = link, Priority = 0 };
            var server = Guid.NewGuid();
            Xray = new PersonalNode { Server = server, Name = "North", Protocol = "xray", File = Vless, Priority = 1 };
        }

        public PersonalNode Awg { get; }
        public PersonalNode Xray { get; }
        public List<PersonalNode> Additional { get; } = [];

        private PersonalNode[] Nodes => [Awg, Xray, .. Additional];
        public string Token { get; }
        public string Endpoint { get; }
        public string Invitation { get; }
        public Guid Device { get; } = Guid.NewGuid();
        public long Version { get; set; } = 1;
        public string State { get; set; } = "allowed";
        public bool AdvertiseOrigin { get; set; }
        public bool OfferMirror { get; set; }
        public bool OfferSecondMirror { get; set; }
        public bool Offline { get; set; }
        public Func<PersonalUsage, PersonalUsage>? Usage { get; set; }
        public Func<byte[], byte[]>? ChangeUsageSignature { get; set; }
        public HttpStatusCode? UsageFailure { get; set; }
        public TaskCompletionSource? PauseUsage { get; set; }
        public TaskCompletionSource? ReadingUsage { get; set; }
        public int UsageRequests { get; private set; }
        public PersonalCatalogStamp? RoutingCatalog { get; set; }
        public string CatalogPayload { get; set; } = string.Empty;
        public int CatalogRequests { get; private set; }
        public bool OriginRemoved { get; set; }
        public long? MirrorVersion { get; set; }
        public bool LoseReport { get; set; }
        public Func<HttpRequestMessage, HttpStatusCode?>? BeforeRequest { get; set; }
        public long? InvalidSignatureVersion { get; set; }
        public string? Hwid { get; private set; }
        public string? Installation { get; private set; }
        public int Registrations { get; private set; }
        public int NotModified { get; private set; }
        public int Heads { get; private set; }
        public TaskCompletionSource? PauseRoutes { get; set; }
        public TaskCompletionSource? ReadingRoutes { get; set; }
        public int MirrorRequests { get; private set; }
        public int SecondMirrorRequests { get; private set; }
        public List<long> Reports { get; } = [];

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _signer.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var response = Handle(request);
            if (request.RequestUri!.AbsolutePath.EndsWith("/routes", StringComparison.Ordinal) && PauseRoutes is { } hold)
            {
                ReadingRoutes?.TrySetResult();
                return ResumeAsync(response, hold.Task, ct);
            }

            if (request.RequestUri!.AbsolutePath == _root + "/usage" && PauseUsage is { } paused)
            {
                ReadingUsage?.TrySetResult();
                return ResumeAsync(response, paused.Task, ct);
            }

            return Task.FromResult(response);
        }

        private static async Task<HttpResponseMessage> ResumeAsync(
            HttpResponseMessage response,
            Task paused,
            CancellationToken ct)
        {
            await paused.WaitAsync(ct).ConfigureAwait(false);
            return response;
        }

        private HttpResponseMessage Handle(HttpRequestMessage request)
        {
            var uri = request.RequestUri!;
            Assert.True(uri.Host is IssuerHost or Alias or SecondAlias);
            Assert.Equal("https", uri.Scheme);
            Assert.Equal("?format=mixed", uri.Query);
            Assert.Empty(uri.Fragment);
            CheckIdentity(request);
            if (request.Method != HttpMethod.Post && BeforeRequest?.Invoke(request) is { } status)
            {
                return new HttpResponseMessage(status);
            }

            var mirror = uri.Host == Alias;
            if (mirror)
            {
                MirrorRequests++;
            }
            else if (uri.Host == SecondAlias)
            {
                SecondMirrorRequests++;
            }
            else if (OriginRemoved)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            else if (Offline)
            {
                throw new HttpRequestException("offline");
            }

            var version = mirror ? MirrorVersion ?? Version : Version;
            if (uri.AbsolutePath == _root + "/usage")
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.False(request.Headers.Contains("X-AmneziaGeo-Device-Name"));
                Assert.Empty(request.Headers.IfNoneMatch);
                UsageRequests++;
                return UsageResponse(version);
            }

            var snapshot = Snapshot(version);
            var quoted = $"\"{snapshot.Etag}\"";
            if (request.Method == HttpMethod.Post)
            {
                var confirm = _root + "/applied";
                Assert.Equal(confirm, uri.AbsolutePath);
                var condition = Assert.Single(request.Headers.IfMatch);
                Assert.Equal(quoted, condition.Tag);
                var expected = version.ToString(CultureInfo.InvariantCulture);
                var actual = Header(request, "X-AmneziaGeo-Version");
                Assert.Equal(expected, actual);
                if (BeforeRequest?.Invoke(request) is { } rejected)
                {
                    return new HttpResponseMessage(rejected);
                }

                Reports.Add(version);
                if (LoseReport)
                {
                    throw new HttpRequestException("response lost");
                }

                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            if (uri.AbsolutePath == _root)
            {
                Assert.True(request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
                if (request.Method == HttpMethod.Head)
                {
                    Heads++;
                }

                var matches = request.Headers.IfNoneMatch.Any(header => header.Tag == quoted);
                if (matches)
                {
                    NotModified++;
                    return Reply(HttpStatusCode.NotModified, snapshot.Etag, []);
                }

                return Reply(HttpStatusCode.OK, snapshot.Etag, snapshot.Bytes);
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            if (uri.AbsolutePath.EndsWith("/catalog", StringComparison.Ordinal))
            {
                var stamp = RoutingCatalog;
                Assert.NotNull(stamp);
                Assert.Equal("ready", stamp.State);
                var profile = Nodes.First(candidate => candidate.Present && !candidate.Pending);
                var epoch = profile.Generation.ToString(CultureInfo.InvariantCulture);
                var catalogPath = $"{_root}/{profile.Id:D}/{epoch}/{stamp.Revision}/catalog";
                Assert.Equal(catalogPath, uri.AbsolutePath);
                CatalogRequests++;
                var catalogBytes = Encoding.UTF8.GetBytes(CatalogPayload);
                return Reply(HttpStatusCode.OK, stamp.Revision, catalogBytes);
            }

            if (uri.AbsolutePath.EndsWith("/routes", StringComparison.Ordinal))
            {
                var awg = Awg.Id.ToString("D");
                var member = uri.AbsolutePath.Contains(awg, StringComparison.Ordinal) ? Awg : Xray;
                var routes = member.Routes!;
                var expected = $"{_root}/{member.Id:D}/{member.Generation}/{routes.Revision}/routes";
                Assert.Equal(expected, uri.AbsolutePath);
                member.RouteRequests++;
                var body = member.CorruptRoutes ? routes with { Addresses = ["0.0.0.0/0"] } : routes;
                var payload = body.Encode();
                var content = Encoding.UTF8.GetBytes(payload);
                return Reply(HttpStatusCode.OK, routes.Revision, content);
            }

            var node = Nodes.Single(candidate => candidate.Path(_root) == uri.AbsolutePath);
            var path = node.Path(_root);
            Assert.Equal(path, uri.AbsolutePath);
            Assert.True(node.Present && !node.Pending && State == "allowed");
            node.Requests++;
            if (node.Fail)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }

            var bytes = Encoding.UTF8.GetBytes(node.File);
            var tag = SubscriptionCodec.Digest(bytes);
            return Reply(HttpStatusCode.OK, tag, bytes);
        }

        private static string Header(HttpRequestMessage request, string key)
        {
            var values = request.Headers.GetValues(key);
            return Assert.Single(values);
        }

        private void CheckIdentity(HttpRequestMessage request)
        {
            var client = Header(request, "X-AmneziaGeo-Client");
            var connecting = request.Headers.Contains("X-AmneziaGeo-Connect");
            Assert.Equal("1", client);
            Assert.False(connecting);
            var authorization = Header(request, "Authorization");
            var expected = $"Bearer {Token}";
            Assert.Equal(expected, authorization);
            var hwid = Header(request, "X-Hwid");
            var installation = Header(request, "X-AmneziaGeo-Installation");
            Assert.NotEmpty(hwid);
            Assert.Equal(64, installation.Length);
            Assert.NotEqual(Token, installation);
            Assert.NotEqual(hwid, installation);
            Hwid ??= hwid;
            Installation ??= installation;
            Assert.Equal(Hwid, hwid);
            Assert.Equal(Installation, installation);
            if (request.Headers.Contains("X-AmneziaGeo-Device-Name"))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal(_root, request.RequestUri!.AbsolutePath);
                var value = Header(request, "X-AmneziaGeo-Device-Name");
                var name = Base64Url.DecodeFromChars(value);
                Assert.NotEmpty(name);
                Registrations++;
            }
        }

        private static HttpResponseMessage Reply(HttpStatusCode status, string tag, byte[] bytes)
        {
            var response = new HttpResponseMessage(status) { Content = new ByteArrayContent(bytes) };
            var quoted = $"\"{tag}\"";
            response.Headers.ETag = new EntityTagHeaderValue(quoted);
            return response;
        }

        private (byte[] Bytes, string Etag) Snapshot(long version)
        {
            if (_snapshots.TryGetValue(version, out var saved))
            {
                return saved;
            }

            var items = new List<PersonalItem>();
            var revoked = new List<PersonalWithdrawal>();
            foreach (var node in Nodes)
            {
                if (State == "allowed" && node.Present)
                {
                    var item = node.Item(_root, items.Count);
                    items.Add(item);
                }

                if (node.Withdrawn is { } generation)
                {
                    var withdrawal = new PersonalWithdrawal(node.Id, generation);
                    revoked.Add(withdrawal);
                }
            }

            var title = State == "allowed" ? "My profiles" : string.Empty;
            var alias = $"https://{Alias}{_root}?format=mixed";
            var secondary = $"https://{SecondAlias}{_root}?format=mixed";
            var mirrors = State != "allowed" || !OfferMirror ? Array.Empty<string>()
                : OfferSecondMirror ? new[] { alias, secondary } : new[] { alias };
            if (AdvertiseOrigin && State == "allowed")
            {
                mirrors = [Endpoint, .. mirrors];
            }

            var profiles = items.ToArray();
            var withdrawals = revoked.ToArray();
            var manifest = new PersonalManifest(
                _issuer, _key, _subscription, Device, version, State, title, mirrors, profiles, withdrawals)
            {
                RoutingCatalog = RoutingCatalog,
            };
            var envelope = Sign(manifest);
            var digest = SubscriptionCodec.Digest(envelope);
            var snapshot = (envelope, digest[..32]);
            _snapshots.Add(version, snapshot);
            return snapshot;
        }

        private HttpResponseMessage UsageResponse(long version)
        {
            if (UsageFailure is { } failure)
            {
                return new HttpResponseMessage(failure);
            }

            if (Usage is null)
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var at = DateTimeOffset.FromUnixTimeSeconds(1760000000);
            const long two = 2 * GiB;
            const long four = 4 * GiB;
            const long five = 5 * GiB;
            var total = new PersonalTraffic(five, GiB);
            var current = new PersonalTraffic(four, GiB);
            var office = new PersonalProfileUsage(Awg.Id, two, GiB);
            var north = new PersonalProfileUsage(Xray.Id, two, 0);
            var profiles = new[] { office, north };
            var sample = new PersonalUsage(
                "personal-usage-v1", _issuer, _subscription, Device, version, at, true, total, current, profiles);
            var report = Usage(sample);
            var signed = Sign(report);
            var result = ChangeUsageSignature?.Invoke(signed) ?? signed;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(result) };
        }

        public string ExportLegacy()
        {
            var profile = Guid.Parse(LegacyXray[5..]);
            return ExportTicket(profile);
        }

        public string ExportTicket(Guid profile)
        {
            var fingerprint = XrayHelloVerifier.Fingerprint(Vless);
            var subscription = new string('a', 64);
            var credential = new string('b', 64);
            var ticket = new
            {
                purpose = "xray-hello-ticket-v1",
                address = "https://issuer.example/api/hello",
                signingKey = _key,
                node = _issuer,
                profile,
                fingerprint,
                subscription,
                credential,
            };
            var envelope = Sign(ticket);
            var encoded = Base64Url.EncodeToString(envelope);
            return Vless.Replace("#Paris", $"&ag-hello={encoded}#Paris", StringComparison.Ordinal);
        }

        private byte[] Sign<T>(T document)
        {
            var body = JsonSerializer.SerializeToUtf8Bytes(document, JsonSerializerOptions.Web);
            var format = DSASignatureFormat.IeeeP1363FixedFieldConcatenation;
            var proof = _signer.SignData(body, HashAlgorithmName.SHA256, format);
            if (document is PersonalManifest manifest && manifest.Version == InvalidSignatureVersion)
            {
                proof[0] ^= 1;
            }

            var payload = Base64Url.EncodeToString(body);
            var signature = Base64Url.EncodeToString(proof);
            var message = new { senderId = _issuer, payload, signature };
            return JsonSerializer.SerializeToUtf8Bytes(message);
        }
    }
}
