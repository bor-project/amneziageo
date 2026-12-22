using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AmneziaGeo.Decl;

public static partial class TestUpdateFeed
{
    public const string DefaultBaseUrl = "https://aleksej.ddns.net/amneziageo/test/";
    public const string AvailableSetting = "test-update-available";

    private const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MIIBojANBgkqhkiG9w0BAQEFAAOCAY8AMIIBigKCAYEA7I5O/67U0PQGZCVi8ATB
        /TN57w8uGM22xdfoM2UI5t7kG/Emnws7htTPKEvxHZ0mXlblwA6dfVMeqEy4y4xF
        4DMtlykBzMbbcq8tJED+bkisfuiAXB3udP7O3uUbrETrYNf8lBgWXOxtNhvdztNd
        gMLIcAJ0l3nReXQqIUlkXcUsihx7VZHBJuYDhTdVK+CdWnfl1YnPISxx5X6nsYXi
        SOInJSyhPVD/z1WM2v2hN8Gk/QdpvD/FEEMnMiDyJ5AnIPE6HblIGbd6pIAboBmE
        eOxepGNbphFTy+Djd+7S/Ib4sEY8+W4RoIf0/88gpazjldQ1WNipZqxlC6I6RI3r
        XajIt0UvxfSTPQ6bmX+VxuYOI5AH6zNPAyrnNWh1I8b06F0eC01bSxpQoVJHd4lf
        czIoUgct9VsNAGGf2NpXXEg/cUT9o+32NYFeKbdfe+KASxSQ/Mj5oAULnXWnqfzS
        pgBeijBtL1sjllpWG1cH1Wk+1cvgmzrQNmxAExmnfMsVAgMBAAE=
        -----END PUBLIC KEY-----
        """;

    private static readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        MaxResponseContentBufferSize = 1024 * 1024,
    };

    public static string? BaseUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), UpdateSources.AutoWord, StringComparison.OrdinalIgnoreCase))
        {
            return DefaultBaseUrl;
        }

        return UpdateSources.Base(value) is { } url && new Uri(url).Scheme == Uri.UriSchemeHttps ? url : null;
    }

    public static UpdateRoute Route(string root = DefaultBaseUrl) =>
        new(UpdateChannels.Test, root + "client/index.json", string.Empty, true, false, string.Empty);

    internal static Task<UpdateRelease?> ReadAsync(string indexUrl, Action<string> reading, CancellationToken ct) =>
        ReadAsync(_http, indexUrl, PublicKey, reading, ct);

    internal static async Task<UpdateRelease?> ReadAsync(HttpClient http, string indexUrl, string publicKey, Action<string> reading, CancellationToken ct)
    {
        var index = new Uri(indexUrl);
        reading(indexUrl);
        using var response = await http.GetAsync(index, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var catalog = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        if (catalog.RootElement.ValueKind != JsonValueKind.Object
            || !catalog.RootElement.TryGetProperty("releases", out var tags)
            || tags.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("Invalid test release index.");
        }

        if (tags.GetArrayLength() == 0)
        {
            return null;
        }

        var tag = tags[0].ValueKind == JsonValueKind.String ? tags[0].GetString() ?? string.Empty : string.Empty;
        var match = TagPattern().Match(tag);
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version))
        {
            throw new JsonException("Invalid test release tag.");
        }

        var manifestUrl = new Uri(index, tag + "/update.json");
        var signatureUrl = new Uri(manifestUrl, "update.json.sig");
        reading(manifestUrl.AbsoluteUri);
        var body = await http.GetByteArrayAsync(manifestUrl, ct).ConfigureAwait(false);
        reading(signatureUrl.AbsoluteUri);
        var signature = await http.GetByteArrayAsync(signatureUrl, ct).ConfigureAwait(false);

        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKey);
        if (!rsa.VerifyData(body, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
        {
            throw new CryptographicException("Invalid test update signature.");
        }

        var manifest = UpdateFeed.ParseManifest(Encoding.UTF8.GetString(body));
        if (manifest is not { Channel: UpdateChannels.Test, Installers.Count: > 0 }
            || !string.Equals(manifest.Tag, tag, StringComparison.Ordinal)
            || !string.Equals(manifest.Version, version.ToString(), StringComparison.Ordinal)
            || manifest.Installers.Any(asset => asset is null || !IsAsset(asset))
            || (!string.IsNullOrEmpty(manifest.Setup)
                && !manifest.Installers.Any(asset => string.Equals(asset.Name, manifest.Setup, StringComparison.Ordinal))))
        {
            throw new JsonException("Invalid test update manifest.");
        }

        return new UpdateRelease(manifest, manifestUrl);
    }

    private static bool IsAsset(UpdateAsset asset) =>
        IsFile(asset.Name, asset.Sha256, asset.Size)
        && (asset.Patch is not { } patch || IsFile(patch.Name, patch.Sha256, patch.Size));

    private static bool IsFile(string? name, string? hash, long size) =>
        name is { Length: > 0 and <= 240 } && char.IsAsciiLetterOrDigit(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
        && hash is { Length: 64 } && hash.All(Uri.IsHexDigit) && size > 0;

    [GeneratedRegex(@"\Av((?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*))-test\.[1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagPattern();
}
