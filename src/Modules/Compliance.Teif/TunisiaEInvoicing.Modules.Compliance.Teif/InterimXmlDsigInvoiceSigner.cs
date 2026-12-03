namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Xml;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// Produces an INTERIM enveloped XMLDSig signature (RSA-SHA256, exclusive C14N, SHA-256 digest).
/// Explicitly NOT XAdES, NOT a qualified signature, and NOT accepted by TTN (ADR 0007, OPEN question 3).
/// </summary>
internal sealed class InterimXmlDsigInvoiceSigner : IInvoiceSigner
{
    private const int MinimumRsaKeySizeBits = 2048;

    private readonly ISystemClock _clock;
    private readonly IInvoiceSignatureVerifier _verifier;

    public InterimXmlDsigInvoiceSigner(
        ISystemClock clock,
        IInvoiceSignatureVerifier verifier)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
    }

    public byte[] Sign(byte[] unsignedXmlBytes, SigningMaterial material)
    {
        ArgumentNullException.ThrowIfNull(unsignedXmlBytes);
        ArgumentNullException.ThrowIfNull(material);

        if (unsignedXmlBytes.Length == 0)
        {
            throw new ArgumentException("Unsigned XML payload must not be empty.", nameof(unsignedXmlBytes));
        }

        ValidateSigningCertificate(material.Certificate, _clock.UtcNow.UtcDateTime);

        using var rsaPrivateKey = material.Certificate.GetRSAPrivateKey()
            ?? throw new CryptographicException("Signing certificate does not have an accessible RSA private key.");

        XmlDocument doc;
        try
        {
            doc = PlaceholderXmlSecurity.LoadHardenedXmlDocument(unsignedXmlBytes);
        }
        catch (XmlPayloadSecurityException)
        {
            throw new CryptographicException("Unsigned XML payload failed security validation.");
        }
        catch (XmlException)
        {
            throw new CryptographicException("Unsigned XML payload is malformed.");
        }

        var root = doc.DocumentElement
            ?? throw new CryptographicException("Document root element is missing.");

        if (!string.Equals(root.NamespaceURI, PlaceholderXmlSecurity.PlaceholderNamespace, StringComparison.Ordinal) ||
            !string.Equals(root.LocalName, PlaceholderXmlSecurity.RootElementName, StringComparison.Ordinal))
        {
            throw new CryptographicException("Document root element does not match expected placeholder root.");
        }

        if (doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl).Count > 0 ||
            doc.GetElementsByTagName("Signature").Count > 0)
        {
            throw new CryptographicException("Document already contains a Signature element.");
        }

        var signedXml = new SignedXml(doc)
        {
            SigningKey = rsaPrivateKey,
            Resolver = null!
        };

        signedXml.SignedInfo!.CanonicalizationMethod = SignedXml.XmlDsigExcC14NTransformUrl;
        signedXml.SignedInfo.SignatureMethod = SignedXml.XmlDsigRSASHA256Url;

        var reference = new Reference
        {
            Uri = string.Empty,
            DigestMethod = SignedXml.XmlDsigSHA256Url
        };
        reference.AddTransform(new XmlDsigEnvelopedSignatureTransform());
        reference.AddTransform(new XmlDsigExcC14NTransform());
        signedXml.AddReference(reference);

        using var publicOnlyCert = X509CertificateLoader.LoadCertificate(material.Certificate.RawData);
        var keyInfo = new KeyInfo();
        keyInfo.AddClause(new KeyInfoX509Data(publicOnlyCert));
        signedXml.KeyInfo = keyInfo;

        signedXml.ComputeSignature();

        var signatureNode = doc.ImportNode(signedXml.GetXml(), deep: true);
        root.AppendChild(signatureNode);

        byte[] signedBytes;
        using (var outStream = new MemoryStream())
        {
            var writerSettings = new XmlWriterSettings
            {
                Encoding = PlaceholderXmlSecurity.Utf8NoBom,
                Indent = false,
                OmitXmlDeclaration = false,
                NewLineHandling = NewLineHandling.Entitize,
                CloseOutput = false
            };

            using (var writer = XmlWriter.Create(outStream, writerSettings))
            {
                doc.Save(writer);
                writer.Flush();
            }

            signedBytes = outStream.ToArray();
        }

        // Mandatory immediate self-check via the hardened verifier before returning signed bytes.
        var verification = _verifier.Verify(signedBytes, material.CertificateThumbprint);
        if (!verification.IsValid)
        {
            throw new CryptographicException($"Immediate self-verification failed ({verification.ErrorCode}).");
        }

        return signedBytes;
    }

    internal static void ValidateSigningCertificate(X509Certificate2 certificate, DateTime utcNow)
    {
        if (!certificate.HasPrivateKey)
        {
            throw new CryptographicException("Signing certificate does not contain a private key.");
        }

        using var rsaPublic = certificate.GetRSAPublicKey();
        if (rsaPublic is null || rsaPublic.KeySize < MinimumRsaKeySizeBits)
        {
            throw new CryptographicException($"Signing certificate must use RSA with at least {MinimumRsaKeySizeBits} bits.");
        }

        var notBeforeUtc = certificate.NotBefore.ToUniversalTime();
        var notAfterUtc = certificate.NotAfter.ToUniversalTime();
        if (utcNow < notBeforeUtc)
        {
            throw new CryptographicException("Signing certificate is not yet valid.");
        }

        if (utcNow > notAfterUtc)
        {
            throw new CryptographicException("Signing certificate has expired.");
        }

        var keyUsage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage is not null && !keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
        {
            throw new CryptographicException("Signing certificate key usage forbids digital signatures.");
        }
    }
}
