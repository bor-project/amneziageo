using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class PersonalCodecTests : IDisposable
{
    private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly Guid _issuer = Guid.NewGuid();
    private readonly Guid _subscription = Guid.NewGuid();
    private readonly Guid _device = Guid.NewGuid();
    private readonly Guid _profile = Guid.NewGuid();
    private readonly string _token = new('b', 64);
    private readonly string _revision = new('a', 64);
    private readonly PersonalInvitation _invitation;
    private readonly PersonalManifest _manifest;
    private readonly string _address;
    private readonly string _link;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalCodecTests()
    {
        var publicKey = _signer.ExportSubjectPublicKeyInfo();
        var key = Base64Url.EncodeToString(publicKey);
        var path = $"/custom/sub/personal/{_subscription:D}";
        _address = $"https://issuer.example:8443{path}?format=mixed";
        _link = $"{_address}#ag2.{_issuer:D}.{key}.{_token}";
        _invitation = PersonalInvitation.Parse(_link);
        var file = $"{path}/{_profile:D}/3/{_revision}?format=mixed";
        var peer = Guid.NewGuid();
        var ready = new PersonalItem(_profile, peer, "xray", 3, 0, 0, "ready", "Node", _revision, file);
        var other = Guid.NewGuid();
        var pending = new PersonalItem(other, _issuer, "awg", 1, 1, null, "pending", "", null, null);
        var retired = new PersonalWithdrawal(_profile, 2);
        var mirror = $"https://alias.example:8443{path}?format=mixed";
        _manifest = new PersonalManifest(
            _issuer, key, _subscription, _device, 7, "allowed", "Office", [mirror], [pending, ready], [retired]);
    }

    public void Dispose() => _signer.Dispose();

    [Fact]
    public void InvitationSeparatesCredentialsFromRequestsAndDiagnosticStrings()
    {
        var personal = PersonalInvitation.LooksLike(_link);
        var ordinary = PersonalInvitation.LooksLike(_address);
        var display = _invitation.ToString();
        Assert.True(personal);
        Assert.False(ordinary);
        Assert.DoesNotContain(_token, display);
        Assert.Equal(_address, _invitation.Endpoint.AbsoluteUri);
        Assert.Equal(_issuer, _invitation.Issuer);
        Assert.Equal(_subscription, _invitation.Subscription);
        Assert.Equal(_token, _invitation.Token);
    }

    [Theory]
    [InlineData("https://", "http://")]
    [InlineData("issuer.example", "user@issuer.example")]
    [InlineData("/custom", "//foreign.example/custom")]
    [InlineData("/custom", "/dir/../custom")]
    [InlineData("/custom", "/dir/%2e%2e/custom")]
    [InlineData("/personal/", "/")]
    [InlineData("?format=mixed", "?format=mixed&format=mixed")]
    [InlineData("?format=mixed", "?format=mixed&protocol=happ")]
    [InlineData("?format=mixed", "?format=mixed&protocol=awg&protocol=xray")]
    [InlineData("#ag2.", "#ag1.")]
    [InlineData("#ag2.", "#ag2.invalid.")]
    public void RejectsMalformedInvitations(string from, string to)
    {
        var link = _link.Replace(from, to, StringComparison.Ordinal);
        var error = Assert.Throws<InvalidOperationException>(() => PersonalInvitation.Parse(link));
        Assert.DoesNotContain(_token, error.Message);
    }

    [Fact]
    public void PersonalSelectorBindsTheSignedManifestAndItsDownloadAndMirrorUrls()
    {
        var link = _link.Replace("?format=mixed", "?format=mixed&protocol=xray", StringComparison.Ordinal);
        var invitation = PersonalInvitation.Parse(link);
        Assert.Equal("xray", invitation.Protocol);
        Assert.Equal(_invitation.Subscription, invitation.Subscription);
        Assert.Equal(_invitation.Endpoint.Authority, invitation.Endpoint.Authority);

        var payload = Payload();
        var mixed = Sign(payload);
        Assert.Throws<InvalidOperationException>(() => PersonalCodec.Verify(invitation, mixed.Bytes, mixed.ETag, null, 0, ""));
        payload["protocol"] = "xray";
        var rows = payload["items"]!.AsArray();
        rows.RemoveAt(0);
        rows[0]!["url"] = _manifest.Items[1].Url + "&protocol=xray";
        payload["mirrors"]![0] = _manifest.Mirrors[0] + "&protocol=xray";
        var selected = Sign(payload);
        var accepted = PersonalCodec.Verify(invitation, selected.Bytes, selected.ETag, null, 0, "");
        var profile = Assert.Single(accepted.Items);
        Assert.Equal("xray", profile.Protocol);
        Assert.Equal("xray", accepted.Protocol);
        Assert.Throws<InvalidOperationException>(() => Verify(selected));

        rows[0]!["url"] = _manifest.Items[1].Url;
        var swapped = Sign(payload);
        Assert.Throws<InvalidOperationException>(() => PersonalCodec.Verify(invitation, swapped.Bytes, swapped.ETag, null, 0, ""));
    }

    [Fact]
    public void AcceptsNullPendingNameAndEarlierWithdrawalForReissuedProfile()
    {
        var payload = Payload();
        payload["items"]![0]!["name"] = null;
        var response = Sign(payload);
        var result = PersonalCodec.Verify(_invitation, response.Bytes, response.ETag, null, 0, "");
        Assert.Equal(_profile, result.Items[0].Id);
        Assert.Equal("pending", result.Items[1].State);
        Assert.Empty(result.Items[1].Name);
        Assert.Equal(_profile, result.Revoked[0].Id);
        var stored = Verify(response, result.Version, response.ETag);
        Assert.Equal(result.Device, stored.Device);
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("unpublished")]
    [InlineData("blocked")]
    [InlineData("revoked")]
    public void AcceptsExplicitWithdrawalsWithoutFileAccess(string state)
    {
        var payload = Payload();
        payload["items"] = new JsonArray();
        payload["mirrors"] = new JsonArray();
        payload["state"] = state;
        payload["title"] = "";
        var response = Sign(payload);
        var result = Verify(response);
        Assert.Equal(state, result.State);
        Assert.Equal(_profile, result.Revoked[0].Id);
    }

    [Fact]
    public void RefusesDifferentSignersAndAlteredOrOutdatedResponses()
    {
        var payload = Payload();
        var signed = Sign(payload);
        var other = Guid.NewGuid();
        var sender = Sign(payload, other);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var unknown = Sign(payload, key: key);
        var modified = new string('0', 32);
        var changed = signed with { ETag = modified };
        Assert.Throws<InvalidOperationException>(() => Verify(sender));
        Assert.Throws<InvalidOperationException>(() => Verify(unknown));
        Assert.Throws<InvalidOperationException>(() => Verify(changed));
        Assert.Throws<InvalidOperationException>(() => Verify(signed, 8, modified));
        Assert.Throws<InvalidOperationException>(() => Verify(signed, 7, modified));
    }

    [Theory]
    [InlineData("issuer")]
    [InlineData("device")]
    [InlineData("subscription")]
    [InlineData("signingKey")]
    [InlineData("purpose")]
    public void RefusesAValidSignatureForAnotherBinding(string field)
    {
        var payload = Payload();
        var other = Guid.NewGuid();
        payload[field] = other;
        Reject(payload);
    }

    [Theory]
    [InlineData("format")]
    [InlineData("purpose")]
    [InlineData("title")]
    [InlineData("items")]
    [InlineData("mirrors")]
    [InlineData("revoked")]
    [InlineData("state")]
    [InlineData("version")]
    public void RejectsMissingAndNullFields(string field)
    {
        var payload = Payload();
        payload.Remove(field);
        Reject(payload);
        payload[field] = null;
        Reject(payload);
    }

    [Theory]
    [InlineData("mirrors")]
    [InlineData("items")]
    [InlineData("revoked")]
    public void RejectsDuplicateAndNullRows(string field)
    {
        var payload = Payload();
        var rows = payload[field]!.AsArray();
        var duplicate = rows[0]!.DeepClone();
        rows.Add(duplicate);
        Reject(payload);
        rows[1] = null;
        Reject(payload);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-4")]
    [InlineData("021")]
    [InlineData("xray-11111111-2222-3333-4444-555555555555")]
    public void RejectsInvalidLegacyMember(string member)
    {
        var payload = Payload();
        payload["items"]![0]!["legacyMember"] = member;
        Reject(payload);
    }

    [Fact]
    public void RejectsRemoteOrDuplicateLegacyMember()
    {
        var payload = Payload();
        var rows = payload["items"]!;
        rows[1]!["legacyMember"] = "xray-11111111-2222-3333-4444-555555555555";
        Reject(payload);
        rows[1]!["server"] = _issuer;
        rows[1]!["protocol"] = "awg";
        rows[1]!["legacyMember"] = "71";
        rows[0]!["legacyMember"] = "71";
        Reject(payload);
    }

    [Fact]
    public void RejectsUnboundedMirrorSets()
    {
        var payload = Payload();
        var mirrors = payload["mirrors"]!.AsArray();
        for (var index = 0; index < 16; index++)
        {
            var alias = $"https://host{index}.example{_invitation.Endpoint.PathAndQuery}";
            mirrors.Add(alias);
        }

        Reject(payload);
    }

    [Theory]
    [InlineData("http://alias.example")]
    [InlineData("https://user@alias.example")]
    [InlineData("https://alias.example/other")]
    [InlineData("https://alias.example#")]
    [InlineData("https://alias.example/path/..")]
    public void RefusesMirrorsOutsideTheSubscription(string prefix)
    {
        var payload = Payload();
        payload["mirrors"]![0] = prefix + _invitation.Endpoint.PathAndQuery;
        Reject(payload);
    }

    [Theory]
    [InlineData("generation")]
    [InlineData("file")]
    [InlineData("digest")]
    [InlineData("id")]
    [InlineData("state")]
    [InlineData("order")]
    [InlineData("protocol")]
    [InlineData("priority")]
    [InlineData("pending")]
    [InlineData("withdrawal")]
    public void RejectsInconsistentAssignments(string fault)
    {
        var payload = Payload();
        var ready = payload["items"]![1]!;
        switch (fault)
        {
            case "generation":
                ready["generation"] = 4;
                break;
            case "file":
                ready["url"] = "https://foreign.example" + _manifest.Items[1].Url;
                break;
            case "digest":
                ready["revision"] = _token;
                break;
            case "id":
                ready["id"] = Guid.Empty;
                break;
            case "state":
                payload["state"] = "revoked";
                break;
            case "order":
                ready["order"] = 1;
                break;
            case "protocol":
                ready["protocol"] = "other";
                break;
            case "priority":
                ready["priority"] = -1;
                break;
            case "pending":
                payload["items"]![0]!["url"] = _manifest.Items[1].Url;
                break;
            case "withdrawal":
                payload["revoked"]![0]!["generation"] = 3;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }

        Reject(payload);
    }

    private JsonObject Payload()
    {
        var node = JsonSerializer.SerializeToNode(_manifest, JsonSerializerOptions.Web);
        return node!.AsObject();
    }

    private void Reject(JsonObject payload)
    {
        var response = Sign(payload);
        var error = Assert.Throws<InvalidOperationException>(() => Verify(response));
        Assert.Equal("configuration-update-invalid", error.Message);
    }

    private PersonalManifest Verify(Response response, long version = 0, string previous = "") =>
        PersonalCodec.Verify(_invitation, response.Bytes, response.ETag, _device, version, previous);

    private Response Sign(JsonObject body, Guid? sender = null, ECDsa? key = null)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        var signer = key ?? _signer;
        var signed = signer.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var senderId = sender ?? _issuer;
        var payload = Base64Url.EncodeToString(bytes);
        var signature = Base64Url.EncodeToString(signed);
        var message = new { senderId, payload, signature };
        var envelope = JsonSerializer.SerializeToUtf8Bytes(message);
        var tag = SubscriptionCodec.Digest(envelope)[..32];
        return new Response(envelope, tag);
    }

    private sealed record Response(byte[] Bytes, string ETag);
}
