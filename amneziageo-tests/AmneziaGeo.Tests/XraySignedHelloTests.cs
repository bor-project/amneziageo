using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class XraySignedHelloTests : IDisposable
{
    private const string Link = "vless://11111111-2222-3333-4444-555555555555@a.example:443?security=reality&type=xhttp&path=%2Fa#Paris";
    private const string Next = "vless://11111111-2222-3333-4444-555555555555@b.example:8443?security=reality&type=xhttp&path=%2Fa#Paris";
    private const string Hello = "https://issuer.example/panel/api/hello";
    private const string Mirror = "https://mirror.example/api/federation/xray/source";
    private const string Feed = "https://issuer.example/panel/sub/test?format=xray";
    private const string Role = "subscriptions";
    private readonly ECDsa _issuer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _mirror = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _peer = Guid.NewGuid();
    private readonly Guid _node = Guid.NewGuid();
    private readonly Guid _profile = Guid.NewGuid();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
    private readonly string _nonce = SignedHelloHttp.Nonce();
    private readonly string _linkId = Token();
    private readonly string _subscription = Hash("subscription");

    public void Dispose()
    {
        _issuer.Dispose();
        _mirror.Dispose();
    }

    [Theory]
    [InlineData(Link)]
    [InlineData("trojan://p%40ss%3Aword@a.example:443?security=tls&type=ws#name")]
    public void TicketBindsOriginalBytesExceptUriFragment(string link)
    {
        var exported = Export(link);
        var ticket = XrayHelloVerifier.ReadTicket(exported);
        Assert.NotNull(ticket);
        Assert.Equal(_owner, ticket.Issuer);
        var renamed = exported[..exported.IndexOf('#')] + "#changed";
        var same = XrayHelloVerifier.ReadTicket(renamed);
        Assert.NotNull(same);
        var altered = exported.Replace("a.example", "other.example", StringComparison.Ordinal);
        var mismatch = XrayHelloVerifier.ReadTicket(altered);
        Assert.Null(mismatch);
        var split = exported.IndexOf('#');
        var withoutFragment = exported[..split] + "&ag-hello=bad";
        var invalid = XrayHelloVerifier.ReadTicket(withoutFragment);
        Assert.Null(invalid);
    }

    [Fact]
    public void VmessFingerprintIncludesNameAndOriginalFieldOrder()
    {
        var fields = new Dictionary<string, string>
        {
            ["v"] = "2", ["ps"] = "Мой профиль", ["id"] = "11111111-2222-3333-4444-555555555555",
            ["add"] = "a.example", ["port"] = "443", ["net"] = "ws", ["tls"] = "tls", ["path"] = "/a+b",
        };
        var original = Vmess(fields);
        fields["ag-hello"] = Ticket(original, Hello, _issuer);
        var exported = Vmess(fields);
        var ticket = XrayHelloVerifier.ReadTicket(exported);
        Assert.NotNull(ticket);
        var unsigned = XrayHelloVerifier.UnsignedLink(exported);
        Assert.Equal(original, unsigned);
        fields["ps"] = "Другое имя";
        var renamed = Vmess(fields);
        var invalid = XrayHelloVerifier.ReadTicket(renamed);
        Assert.Null(invalid);
    }

    [Theory]
    [InlineData("http://issuer.example/api/hello", false)]
    [InlineData("https://issuer.example/api/hello?url=other", false)]
    [InlineData("https://user@issuer.example/api/hello", false)]
    [InlineData("https://issuer.example/panel/api/xray/hello", true)]
    public void TicketRequiresSignedHttpsEndpoint(string address, bool valid)
    {
        var exported = Export(Link, address);
        var ticket = XrayHelloVerifier.ReadTicket(exported);
        Assert.Equal(valid, ticket is not null);
        var other = Export(Link, address, _mirror);
        var mismatch = XrayHelloVerifier.ReadTicket(other);
        Assert.Null(mismatch);
    }

    [Theory]
    [InlineData("offered")]
    [InlineData("revoked")]
    [InlineData("unpublished")]
    public void SignedStatusRequiresMatchingNonceProfileTimeAndRevision(string status)
    {
        var ticket = ReadTicket();
        var body = Reply(ticket, status);
        var valid = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.NotNull(valid);
        Assert.Equal(status, valid.Status);
        Assert.Equal(status == "offered", valid.Offer is not null);
        var nonce = SignedHelloHttp.Nonce();
        var replay = XrayHelloVerifier.ReadResponse(ticket, body, nonce, _now, 0);
        Assert.Null(replay);
        var newer = valid.Revision + 1;
        var rollback = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, newer);
        Assert.Null(rollback);
        var future = _now.AddMinutes(4);
        var stale = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, future, 0);
        Assert.Null(stale);
        var other = ticket with { Profile = Guid.NewGuid() };
        var mismatch = XrayHelloVerifier.ReadResponse(other, body, _nonce, _now, 0);
        Assert.Null(mismatch);
        var changed = ticket with { SigningKey = PublicKey(_mirror) };
        var forged = XrayHelloVerifier.ReadResponse(changed, body, _nonce, _now, 0);
        Assert.Null(forged);
    }

    [Fact]
    public void MirrorPermissionMustBindPeerGrantAndExpiry()
    {
        var ticket = ReadTicket();
        var valid = Source(ticket, "full");
        var wrongPeer = Source(ticket, "public", wrongPeer: true);
        var expired = Source(ticket, "public", expired: true);
        var allowed = Sources(ticket, valid, wrongPeer, expired);
        var single = Assert.Single(allowed);
        Assert.Equal("full", single.View);
        var none = Sources(ticket);
        Assert.Empty(none);
    }

    [Fact]
    public void FullSourcePicksBoundMemberAndChecksDigestAndSigner()
    {
        var ticket = ReadTicket();
        var entry = Source(ticket, "full");
        var allowed = Sources(ticket, entry);
        var source = Assert.Single(allowed);
        var body = Replica(ticket, "full", _mirror);
        var verified = XrayMirrorVerifier.ReadReplica(ticket, source, body, _nonce, _now);
        Assert.NotNull(verified);
        var update = XrayReplicaSelection.Select(Link, Link, verified);
        Assert.NotNull(update);
        Assert.Equal(Next, update.Value.Selected);
        Assert.Equal(Next, update.Value.Variants);
        var tampered = Replica(ticket, "full", _mirror, wrongDigest: true);
        var mismatch = XrayMirrorVerifier.ReadReplica(ticket, source, tampered, _nonce, _now);
        Assert.Null(mismatch);
        var other = Replica(ticket, "full", _issuer);
        var invalid = XrayMirrorVerifier.ReadReplica(ticket, source, other, _nonce, _now);
        Assert.Null(invalid);
        var late = _now.AddMinutes(2);
        var stale = XrayMirrorVerifier.ReadReplica(ticket, source, body, _nonce, late);
        Assert.Null(stale);
    }

    [Fact]
    public void PublicProjectionChangesOnlyUnambiguousCompatibleAddresses()
    {
        var ticket = ReadTicket();
        var entry = Source(ticket, "public");
        var allowed = Sources(ticket, entry);
        var source = Assert.Single(allowed);
        var body = Replica(ticket, "public", _mirror);
        var verified = XrayMirrorVerifier.ReadReplica(ticket, source, body, _nonce, _now);
        Assert.NotNull(verified);
        var update = XrayReplicaSelection.Select(Link, Link, verified);
        Assert.NotNull(update);
        Assert.Equal(Next, update.Value.Selected);
        var second = Link.Replace("a.example", "other.example", StringComparison.Ordinal);
        var variants = $"{Link}\n{second}";
        var ambiguous = XrayReplicaSelection.Select(Link, variants, verified);
        Assert.Null(ambiguous);
        var incompatible = Link.Replace("xhttp", "ws", StringComparison.Ordinal);
        var unsupported = XrayReplicaSelection.Select(incompatible, incompatible, verified);
        Assert.Null(unsupported);
        var downgrade = Replica(ticket, "full", _mirror);
        var invalid = XrayMirrorVerifier.ReadReplica(ticket, source, downgrade, _nonce, _now);
        Assert.Null(invalid);
    }

    private XraySignedTicket ReadTicket()
    {
        var exported = Export(Link);
        var ticket = XrayHelloVerifier.ReadTicket(exported);
        Assert.NotNull(ticket);
        return ticket;
    }

    internal string Export(
        string link,
        string address = Hello,
        ECDsa? signer = null,
        Guid? profile = null)
    {
        var index = link.IndexOf('#');
        var body = link[..index];
        var key = signer ?? _issuer;
        var encoded = Ticket(body, address, key, profile);
        return $"{body}&ag-hello={encoded}{link[index..]}";
    }

    private string Ticket(
        string body,
        string address,
        ECDsa signer,
        Guid? profile = null)
    {
        var data = new
        {
            purpose = "xray-hello-ticket-v1", address, signingKey = PublicKey(_issuer), node = _node,
            profile = profile ?? _profile, fingerprint = Hash(body), subscription = _subscription, credential = Hash("credential"),
        };
        var envelope = Sign(signer, _owner, data);
        return Base64Url.EncodeToString(envelope);
    }

    [Theory]
    [InlineData("ready", true)]
    [InlineData("compact", true)]
    [InlineData("malformed", false)]
    [InlineData("extra", false)]
    [InlineData("other-profile", false)]
    public void StandaloneSignedRoutesNeedExactFeaturesAndProfile(string scenario, bool accepted)
    {
        var ticket = ReadTicket();
        var routes = RouteSamples.Build();
        var compact = scenario == "compact";
        var stamp = RouteSamples.Stamp(routes, compact);
        var profile = scenario == "other-profile" ? Guid.NewGuid() : ticket.Profile;
        var features = new Dictionary<string, object>
        {
            ["xrayProfile"] = new
            {
                ticket.Issuer, ticket.Node, profile, ticket.Subscription, ticket.Member,
                variants = new[] { ticket.Fingerprint },
            },
            ["routes"] = scenario == "malformed" ? stamp with { Dns = ["not-an-address"] } : stamp,
        };
        if (scenario == "extra")
        {
            features.Add("extra", false);
        }

        var offer = new { server = "amneziageo", version = "1", client = "sample", features };
        var data = new
        {
            purpose = "xray-hello-response-v1", ticket.Issuer, ticket.Node, ticket.Profile, ticket.Fingerprint,
            ticket.Subscription, nonce = _nonce, revision = _now.ToUnixTimeMilliseconds(), issuedAt = _now, status = "offered", offer,
        };
        var body = Sign(_issuer, _owner, data);
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.Equal(accepted, answer is not null);
        Assert.Null(answer?.Offer?.Subscription());
    }

    private byte[] Reply(XraySignedTicket ticket, string status, params object[] sources)
    {
        var nextBody = Next[..Next.IndexOf('#')];
        var features = new
        {
            subscription = new { url = Feed, revision = Hash("set")[..32], configurationRevision = Hash(Next) },
            xrayProfile = new
            {
                ticket.Issuer, ticket.Node, ticket.Profile, ticket.Subscription, ticket.Member,
                variants = new[] { Hash(nextBody) },
            },
            xraySources = sources,
        };
        var offer = status == "offered" ? new { server = "amneziageo", version = "1", client = "sample", features } : null;
        var data = new
        {
            purpose = "xray-hello-response-v1", ticket.Issuer, ticket.Node, ticket.Profile, ticket.Fingerprint,
            ticket.Subscription, nonce = _nonce, revision = _now.ToUnixTimeMilliseconds(), issuedAt = _now, status, offer,
        };
        return Sign(_issuer, _owner, data);
    }

    private object Source(
        XraySignedTicket ticket,
        string view,
        bool wrongPeer = false,
        bool expired = false)
    {
        var expiresAt = expired ? _now.AddMinutes(-1) : _now.AddMinutes(1);
        var data = new
        {
            purpose = "xray-hello-source-v1", ticket.Issuer, recipient = wrongPeer ? _owner : _peer,
            link = _linkId, role = Role, publicOnly = view == "public", grant = Token(), ticket.Node,
            ticket.Profile, ticket.Subscription, address = Mirror, expiresAt,
        };
        var signed = Sign(_issuer, _owner, data);
        var pass = JsonSerializer.Deserialize<JsonElement>(signed);
        return new { server = _peer, role = Role, view, address = Mirror, signingKey = PublicKey(_mirror), expiresAt, pass };
    }

    private IReadOnlyList<XrayVerifiedSource> Sources(XraySignedTicket ticket, params object[] sources)
    {
        var body = Reply(ticket, "offered", sources);
        var answer = XrayHelloVerifier.ReadResponse(ticket, body, _nonce, _now, 0);
        Assert.NotNull(answer);
        Assert.NotNull(answer.Offer);
        return XrayMirrorVerifier.Sources(ticket, answer.Offer, _now);
    }

    private byte[] Replica(
        XraySignedTicket ticket,
        string view,
        ECDsa key,
        bool wrongDigest = false)
    {
        var profiles = new[]
        {
            new { id = Guid.NewGuid(), name = "other", links = new[] { Link } },
            new { id = ticket.Profile, name = "member", links = new[] { Next } },
        };
        var address = new { host = "b.example", port = 8443, transport = "xhttp", security = "reality" };
        var projection = new { id = ticket.Profile, addresses = new[] { address } };
        var revision = wrongDigest ? Hash(Link) : Hash(Next);
        var data = new
        {
            purpose = "xray-hello-source-response-v1", ticket.Issuer, server = _peer, link = _linkId, role = Role,
            ticket.Node, ticket.Profile, ticket.Subscription, nonce = _nonce, revision = 5, issuedAt = _now, view,
            profiles = view == "full" ? profiles : null, projection = view == "public" ? projection : null,
            configurationRevision = view == "full" ? revision : null,
        };
        return Sign(key, _peer, data);
    }

    private static byte[] Sign(ECDsa key, Guid senderId, object data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, JsonSerializerOptions.Web);
        var signed = key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var envelope = new { senderId, payload = Base64Url.EncodeToString(bytes), signature = Base64Url.EncodeToString(signed) };
        return JsonSerializer.SerializeToUtf8Bytes(envelope);
    }

    private static string Token()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Base64Url.EncodeToString(bytes);
    }

    private static string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(digest);
    }

    private static string PublicKey(ECDsa key)
    {
        var bytes = key.ExportSubjectPublicKeyInfo();
        return Base64Url.EncodeToString(bytes);
    }

    private static string Vmess(Dictionary<string, string> fields)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields);
        return "vmess://" + Convert.ToBase64String(bytes);
    }
}
