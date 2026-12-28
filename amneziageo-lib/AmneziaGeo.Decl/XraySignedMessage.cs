using System.Buffers.Text;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

/// <summary>
/// Verifies signed Xray documents against the selected public key.
/// </summary>
internal static class XraySignedMessage
{
    internal const int TicketLimit = 2048;
    internal const int ReplyLimit = 512 * 1024;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
    };

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Envelope(Guid SenderId, string Payload, string Signature);

    internal static JsonElement? Document(ReadOnlyMemory<byte> body, int limit = 704 * 1024)
    {
        if (body.Length == 0 || body.Length > limit)
        {
            return null;
        }

        try
        {
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var json = JsonDocument.Parse(body, options);
            return json.RootElement.ValueKind == JsonValueKind.Object ? json.RootElement.Clone() : null;
        }
        catch (JsonException ex)
        {
            Invalid(ex);
            return null;
        }
    }

    internal static T? Parse<T>(JsonElement element) where T : class
    {
        try
        {
            return element.ValueKind == JsonValueKind.Object ? element.Deserialize<T>(Json) : null;
        }
        catch (JsonException ex)
        {
            Invalid(ex);
            return null;
        }
    }

    internal static T? Read<T>(
        JsonElement envelope,
        Guid? sender,
        string? trustedKey,
        int limit,
        out Guid issuer) where T : class
    {
        issuer = Guid.Empty;
        var signed = Parse<Envelope>(envelope);
        var maxLength = (limit * 4 + 2) / 3;
        if (signed is null || signed.SenderId == Guid.Empty || sender is not null && signed.SenderId != sender
            || signed.Signature.Length != 86 || Decode(signed.Signature, 86) is not { Length: 64 } signature
            || Decode(signed.Payload, maxLength) is not { } payload || payload.Length > limit)
        {
            return null;
        }

        var document = Document(payload, limit);
        if (document is not { } value)
        {
            return null;
        }

        if (trustedKey is null && sender is null && value.TryGetProperty("signingKey", out var embedded)
            && embedded.ValueKind == JsonValueKind.String)
        {
            trustedKey = embedded.GetString();
        }

        using var verifier = OpenKey(trustedKey);
        if (verifier is null)
        {
            return null;
        }

        try
        {
            if (!verifier.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return null;
            }

            issuer = signed.SenderId;
            return Parse<T>(value);
        }
        catch (CryptographicException ex)
        {
            Invalid(ex);
            return null;
        }
    }

    internal static bool ValidKey(string key)
    {
        using var verifier = OpenKey(key);
        return verifier is not null;
    }

    private static ECDsa? OpenKey(string? key)
    {
        if (Decode(key, 128) is not { } bytes)
        {
            return null;
        }

        var verifier = ECDsa.Create();
        try
        {
            verifier.ImportSubjectPublicKeyInfo(bytes, out var used);
            if (used == bytes.Length && verifier.KeySize == 256
                && verifier.ExportParameters(false).Curve.Oid.Value == "1.2.840.10045.3.1.7")
            {
                return verifier;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or NotSupportedException)
        {
            Invalid(ex);
        }

        verifier.Dispose();
        return null;
    }

    internal static byte[]? Decode(string? encoded, int limit)
    {
        if (string.IsNullOrEmpty(encoded) || encoded.Length > limit || !Base64Url.IsValid(encoded))
        {
            return null;
        }

        var bytes = Base64Url.DecodeFromChars(encoded);
        return Base64Url.EncodeToString(bytes) == encoded ? bytes : null;
    }

    internal static string Digest(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var digest = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(digest);
    }

    internal static bool ValidDigest(string? text, int length = 64) =>
        text is not null && text.Length == length && text.All(char.IsAsciiHexDigitLower);

    internal static bool Fresh(DateTimeOffset issuedAt, DateTimeOffset now) =>
        (now - issuedAt).Duration() <= Lifetime;

    internal static bool Endpoint(string? input, string path)
    {
        if (input is not { Length: > 0 and <= 560 } || !input.EndsWith(path, StringComparison.Ordinal)
            || input.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '@' or '?' or '#' or '%')
            || !Uri.TryCreate(input, UriKind.Absolute, out var address) || address.Scheme != Uri.UriSchemeHttps
            || address.Port == 0 || address.AbsoluteUri != input
            || address.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            return false;
        }

        return address.AbsolutePath.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.');
    }

    [Conditional("DEBUG")]
    internal static void Invalid(Exception error)
    {
        var kind = error.GetType().Name;
        Debug.WriteLine(kind, "Invalid signed Xray document");
    }
}
