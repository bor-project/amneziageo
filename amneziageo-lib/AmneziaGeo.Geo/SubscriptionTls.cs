using System.Formats.Asn1;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

/// <summary>
/// Проверяет сертификат источника подписки.
/// </summary>
internal static class SubscriptionTls
{
    private const X509ChainStatusFlags MissingTrust = X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain;

    internal static bool Validate(
        string? host,
        X509Certificate? certificate,
        X509Chain? chain,
        SslPolicyErrors errors,
        bool pinned,
        X509Certificate2Collection roots)
    {
        if (certificate is null || errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable))
        {
            throw new Rejection("Agent_SubscriptionTlsMissing");
        }

        using var copy = certificate is X509Certificate2 ? null : new X509Certificate2(certificate);
        var leaf = copy ?? (X509Certificate2)certificate;
        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
            || string.IsNullOrEmpty(host) || !leaf.MatchesHostname(host, allowWildcards: true, allowCommonName: false))
        {
            throw new Rejection("Agent_SubscriptionTlsName");
        }

        var now = DateTime.UtcNow;
        CheckCertificate(leaf, now);
        var status = X509ChainStatusFlags.NoError;
        if (chain is not null)
        {
            foreach (var item in chain.ChainStatus)
            {
                status |= item.Status;
            }

            for (var index = 1; index < chain.ChainElements.Count; index++)
            {
                var issuer = chain.ChainElements[index].Certificate;
                CheckCertificate(issuer, now);
            }
        }

        if (status.HasFlag(X509ChainStatusFlags.HasWeakSignature))
        {
            throw new Rejection("Agent_SubscriptionTlsWeakSignature");
        }

        if (status.HasFlag(X509ChainStatusFlags.Revoked))
        {
            throw new Rejection("Agent_SubscriptionTlsRevoked");
        }

        if ((status & ~MissingTrust) != 0 || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
        {
            throw new Rejection("Agent_SubscriptionTlsChain");
        }

        if (errors == SslPolicyErrors.None && status == X509ChainStatusFlags.NoError)
        {
            return true;
        }

        if (status == X509ChainStatusFlags.NoError)
        {
            throw new Rejection("Agent_SubscriptionTlsChain");
        }

        if (pinned || CarriedRoots.Prove(leaf, chain, errors, roots))
        {
            return true;
        }

        var key = status.HasFlag(X509ChainStatusFlags.PartialChain)
            ? "Agent_SubscriptionTlsIncomplete" : "Agent_SubscriptionTlsUntrusted";
        throw new Rejection(key);
    }

    private static void CheckCertificate(X509Certificate2 certificate, DateTime now)
    {
        if (now < certificate.NotBefore.ToUniversalTime())
        {
            throw new Rejection("Agent_SubscriptionTlsFuture");
        }

        if (now > certificate.NotAfter.ToUniversalTime())
        {
            throw new Rejection("Agent_SubscriptionTlsExpired");
        }

        var signature = certificate.SignatureAlgorithm.Value;
        if (WeakSignature(signature, certificate.RawDataMemory))
        {
            throw new Rejection("Agent_SubscriptionTlsWeakSignature");
        }

        using var rsa = certificate.GetRSAPublicKey();
        using var ec = certificate.GetECDsaPublicKey();
        if (rsa is { KeySize: < 2048 } || ec is { KeySize: < 256 } || certificate.PublicKey.Oid.Value == "1.2.840.10040.4.1")
        {
            throw new Rejection("Agent_SubscriptionTlsWeakKey");
        }
    }

    internal static bool WeakSignature(string? algorithm, ReadOnlyMemory<byte> encoded)
    {
        const string rsaPss = "1.2.840.113549.1.1.10";
        if (algorithm != rsaPss)
        {
            return algorithm is "1.2.840.113549.1.1.2" or "1.2.840.113549.1.1.3" or "1.2.840.113549.1.1.4"
                or "1.2.840.113549.1.1.5" or "1.3.14.3.2.29" or "1.2.840.10045.4.1" or "1.2.840.10040.4.3";
        }

        // Читает хеш из параметров подписи RSASSA-PSS.
        var reader = new AsnReader(encoded, AsnEncodingRules.DER);
        var certificate = reader.ReadSequence();
        certificate.ReadEncodedValue();
        var signature = certificate.ReadSequence();
        signature.ReadObjectIdentifier();
        if (!signature.HasData)
        {
            return true;
        }

        var parameters = signature.ReadSequence();
        var hashTag = new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true);
        if (!parameters.HasData || parameters.PeekTag() != hashTag)
        {
            return true;
        }

        var algorithmId = parameters.ReadSequence(hashTag).ReadSequence();
        var hash = algorithmId.ReadObjectIdentifier();
        return hash is "1.3.14.3.2.26" or "1.2.840.113549.2.2" or "1.2.840.113549.2.4" or "1.2.840.113549.2.5";
    }

    internal static string? Message(Exception error, string url)
    {
        if (error is not HttpRequestException request)
        {
            return null;
        }

        var key = request.HttpRequestError == HttpRequestError.SecureConnectionError
            ? "Agent_SubscriptionTlsHandshake" : null;
        for (var cause = request.InnerException; cause is not null; cause = cause.InnerException)
        {
            if (cause is Rejection rejection)
            {
                key = rejection.Key;
                break;
            }

            if (cause is AuthenticationException)
            {
                key = "Agent_SubscriptionTlsHandshake";
            }
        }

        if (key is null || !Uri.TryCreate(url, UriKind.Absolute, out var address))
        {
            return null;
        }

        var endpoint = $"{address.Host}:{address.Port}";
        return IpcMessage.Key(key, endpoint);
    }

    private sealed class Rejection : AuthenticationException
    {
        /// <summary>
        /// ctor
        /// </summary>
        internal Rejection(string key) : base(key)
        {
            Key = key;
        }

        internal string Key { get; }
    }
}
