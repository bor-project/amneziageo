using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class TestUpdateFeedTests : IDisposable
{
    private const string Root = "https://feed.example/amneziageo/test/";
    private const string Tag = "v2.0.1.3-test.1";
    private const string Index = Root + "client/index.json";
    private const string Manifest = Root + "client/" + Tag + "/update.json";
    private const string Signature = Manifest + ".sig";
    private const string Asset = "AmneziaGeo-2.0.1.3-win-x64.exe";
    private readonly RSA _signer = RSA.Create(2048);

    [Fact]
    public async Task TheFirstRetainedRelease_HasSignedImmutableAssetAddresses()
    {
        var requests = new List<string>();
        var payload = ManifestBody("2.0.1.3", "test", Asset);
        using var http = Client(IndexBody(Tag, "v2.0.1.4-test.1"), payload, Sign(payload));

        var release = await ReadAsync(http, requests).ConfigureAwait(false);

        Assert.NotNull(release);
        Assert.Equal("2.0.1.3", release.Manifest.Version);
        Assert.Equal(new Uri(Manifest), release.BaseUrl);
        Assert.Equal(new Uri(Root + "client/" + Tag + "/" + Asset), new Uri(release.BaseUrl, release.Manifest.Setup));
        Assert.Equal([Index, Manifest, Signature], requests);
        Assert.Null(TestUpdateFeed.Route(Root).Handed("2.0.1.3"));
    }

    [Fact]
    public async Task EmptyCatalog_HasNoRelease()
    {
        var requests = new List<string>();
        using var http = Client(IndexBody(), [], []);

        Assert.Null(await ReadAsync(http, requests).ConfigureAwait(false));
        Assert.Empty(UpdateSources.FaultKey(TestUpdateFeed.Route(Root), false, null));
        Assert.Equal([Index], requests);
    }

    [Fact]
    public async Task MissingCatalog_IsAReadFailure()
    {
        var requests = new List<string>();
        using var http = new HttpClient(new Answers(new Dictionary<string, byte[]>()));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => ReadAsync(http, requests)).ConfigureAwait(false);

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
        Assert.Equal(UpdateSources.NoReleaseKey, UpdateSources.FaultKey(TestUpdateFeed.Route(Root), false, error));
        Assert.Equal([Index], requests);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"releases":null}""")]
    public async Task InvalidCatalog_IsAReadFailure(string catalog)
    {
        using var http = Client(Encoding.UTF8.GetBytes(catalog), [], []);

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(http, [])).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("../v2.0.1.3-test.1")]
    [InlineData("https://other.example/v2.0.1.3-test.1")]
    [InlineData("v2.0.1.3-beta.1")]
    public async Task InvalidTag_DoesNotRequestAnyRelease(string tag)
    {
        var requests = new List<string>();
        using var http = Client(IndexBody(tag), [], []);

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(http, requests)).ConfigureAwait(false);

        Assert.Equal([Index], requests);
    }

    [Fact]
    public async Task AReplacedManifest_FailsSignatureVerification()
    {
        var original = ManifestBody("2.0.1.3", "test", Asset);
        var changed = ManifestBody("2.0.1.3", "test", "changed.exe");
        using var http = Client(IndexBody(Tag), changed, Sign(original));

        await Assert.ThrowsAsync<CryptographicException>(() => ReadAsync(http, [])).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("2.0.1.4", "test", Asset)]
    [InlineData("2.0.1.3", "beta", Asset)]
    [InlineData("2.0.1.3", "test", "../tool.exe")]
    [InlineData("2.0.1.3", "test", Asset, "v2.0.1.3-test.2")]
    public async Task SignedManifest_MustMatchTheTagAndContainRelativeAssetNames(string version, string channel, string asset, string tag = Tag)
    {
        var payload = ManifestBody(version, channel, asset, tag);
        using var http = Client(IndexBody(Tag), payload, Sign(payload));

        await Assert.ThrowsAsync<JsonException>(() => ReadAsync(http, [])).ConfigureAwait(false);
    }

    [Fact]
    public void TheTestRoot_IsAnHttpsBase()
    {
        Assert.Equal(Index, TestUpdateFeed.Route(TestUpdateFeed.BaseUrl(Root.TrimEnd('/'))!).Url);
        Assert.Equal(TestUpdateFeed.DefaultBaseUrl, TestUpdateFeed.BaseUrl("auto"));
        Assert.Null(TestUpdateFeed.BaseUrl("http://feed.example/"));
        Assert.Null(TestUpdateFeed.BaseUrl("https://user@feed.example/"));
    }

    public void Dispose() => _signer.Dispose();

    private Task<UpdateRelease?> ReadAsync(HttpClient http, List<string> requests) =>
        TestUpdateFeed.ReadAsync(http, Index, _signer.ExportSubjectPublicKeyInfoPem(), requests.Add, CancellationToken.None);

    private byte[] Sign(byte[] payload) => _signer.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private static byte[] IndexBody(params string[] tags) => JsonSerializer.SerializeToUtf8Bytes(new { releases = tags });

    private static byte[] ManifestBody(string version, string channel, string asset, string tag = Tag) =>
        Encoding.UTF8.GetBytes($$"""{"version":"{{version}}","channel":"{{channel}}","tag":"{{tag}}","setup":"{{asset}}","installers":[{"name":"{{asset}}","platform":"windows","arch":"x64","variant":"scd","sha256":"{{new string('a', 64)}}","size":12}]}""");

    private static HttpClient Client(byte[] index, byte[] manifest, byte[] signature) =>
        new(new Answers(new Dictionary<string, byte[]>
        {
            [Index] = index,
            [Manifest] = manifest,
            [Signature] = signature,
        }));

    private sealed class Answers(Dictionary<string, byte[]> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responses.TryGetValue(request.RequestUri!.AbsoluteUri, out var payload)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
