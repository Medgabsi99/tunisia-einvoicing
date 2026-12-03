namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Xml;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// Hardened verifier for the INTERIM enveloped XMLDSig profile (RSA-SHA256, exclusive C14N, SHA-256).
/// Explicitly NOT XAdES, NOT qualified, and NOT TTN-accepted (ADR 0007, OPEN question 3).
/// Performs zero network calls (no OCSP, CRL, or AIA fetching; verifySignatureOnly: true).
/// Never throws on malformed input (except catastrophic OutOfMemoryException).
/// </summary>
internal sealed class InterimXmlDsigInvoiceSignatureVerifier : IInvoiceSignatureVerifier
{
    private const int MinimumRsaKeySizeBits = 2048;

    private readonly ISystemClock _clock;
    private readonly ITeifSchemaValidator _schemaValidator;
    private readonly Action<SignedXml, XmlElement> _loadSignatureXml;

    public InterimXmlDsigInvoiceSignatureVerifier(
        ISystemClock clock,
        ITeifSchemaValidator schemaValidator)
        : this(clock, schemaValidator, static (signedXml, signatureElement) => signedXml.LoadXml(signatureElement))
    {
    }

    internal InterimXmlDsigInvoiceSignatureVerifier(
        ISystemClock clock,
        ITeifSchemaValidator schemaValidator,
        Action<SignedXml, XmlElement> loadSignatureXml)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
        _loadSignatureXml = loadSignatureXml ?? throw new ArgumentNullException(nameof(loadSignatureXml));
    }

    public SignatureVerificationResult Verify(byte[] signedXmlBytes, string expectedCertificateThumbprint)
        => Verify(signedXmlBytes, expectedCertificateThumbprint, _clock.UtcNow);

    public SignatureVerificationResult Verify(
        byte[] signedXmlBytes,
        string expectedCertificateThumbprint,
        DateTimeOffset verificationTime)
    {
        if (signedXmlBytes is null || signedXmlBytes.Length == 0)
        {
            return SignatureVerificationResult.Invalid("xml.empty", "Signed XML payload must not be empty.");
        }

        if (signedXmlBytes.Length > PlaceholderXmlSecurity.MaxXmlBytes)
        {
            return SignatureVerificationResult.Invalid(
                "xml.too_large",
                $"Signed XML payload exceeds maximum permitted size of {PlaceholderXmlSecurity.MaxXmlBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(expectedCertificateThumbprint))
        {
            return SignatureVerificationResult.Invalid("signature.missing_expected_thumbprint", "Expected certificate thumbprint is required.");
        }

        var normalizedExpectedThumbprint = expectedCertificateThumbprint.Trim().ToUpperInvariant();
        if (normalizedExpectedThumbprint.Length != 64 || !IsAsciiHex(normalizedExpectedThumbprint))
        {
            return SignatureVerificationResult.Invalid("signature.invalid_expected_thumbprint", "Expected certificate thumbprint must be a 64-character SHA-256 hex digest.");
        }

        XmlDocument doc;
        try
        {
            doc = PlaceholderXmlSecurity.LoadHardenedXmlDocument(signedXmlBytes);
        }
        catch (XmlPayloadSecurityException ex)
        {
            return SignatureVerificationResult.Invalid(ex.Code, ex.Message);
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or FormatException or InvalidOperationException or NotSupportedException)
        {
            return SignatureVerificationResult.Invalid("xml.malformed", "Signed XML document could not be parsed.");
        }

        try
        {
            if (doc.DocumentType is not null)
            {
                return SignatureVerificationResult.Invalid("xml.dtd_prohibited", "DTD declarations are prohibited.");
            }

            var root = doc.DocumentElement;
            if (root is null ||
                !string.Equals(root.NamespaceURI, PlaceholderXmlSecurity.PlaceholderNamespace, StringComparison.Ordinal) ||
                !string.Equals(root.LocalName, PlaceholderXmlSecurity.RootElementName, StringComparison.Ordinal))
            {
                return SignatureVerificationResult.Invalid("signature.invalid_root", "Document root element or namespace is invalid.");
            }

            // Exact Signature count check across the whole document (reject 0, 2+, or nested Signature clones).
            var dsigSignatures = doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl);
            var anyLocalNameSignatures = doc.GetElementsByTagName("Signature");
            if (dsigSignatures.Count != 1 || anyLocalNameSignatures.Count != 1)
            {
                return SignatureVerificationResult.Invalid("signature.invalid_count", "Document must contain exactly one XMLDSig Signature element.");
            }

            if (dsigSignatures[0] is not XmlElement signatureElement)
            {
                return SignatureVerificationResult.Invalid("signature.invalid_element", "Invalid Signature node.");
            }

            // Anti signature-wrapping: Signature must be a direct trailing element child of the document element.
            var lastChildElement = root.ChildNodes.OfType<XmlElement>().LastOrDefault();
            if (!ReferenceEquals(signatureElement.ParentNode, root) ||
                !ReferenceEquals(lastChildElement, signatureElement))
            {
                return SignatureVerificationResult.Invalid("signature.wrapping_detected", "Signature element must be the trailing direct child of the root element.");
            }

            // Structural validation of the signed placeholder document against the embedded XSD.
            var xsdValidation = _schemaValidator.Validate(signedXmlBytes);
            if (!xsdValidation.IsValid)
            {
                return SignatureVerificationResult.Invalid("xml.schema_invalid", "Signed XML fails placeholder XSD schema validation.");
            }

            // Inspect raw Signature XML BEFORE calling SignedXml.LoadXml so untrusted transforms/algorithms
            // can never be instantiated via CryptoConfig.
            var preLoadError = ValidateRawSignatureStructure(signatureElement);
            if (preLoadError is not null)
            {
                return preLoadError;
            }

            var signedXml = new SignedXml(doc)
            {
                Resolver = null!
            };

            _loadSignatureXml(signedXml, signatureElement);

            // Defence-in-depth post-LoadXml checks.
            if (signedXml.SignedInfo is null ||
                !string.Equals(signedXml.SignedInfo.CanonicalizationMethod, SignedXml.XmlDsigExcC14NTransformUrl, StringComparison.Ordinal) ||
                !string.Equals(signedXml.SignedInfo.SignatureMethod, SignedXml.XmlDsigRSASHA256Url, StringComparison.Ordinal))
            {
                return SignatureVerificationResult.Invalid("signature.disallowed_algorithm", "Signature algorithms do not match the required interim profile.");
            }

            if (signedXml.SignedInfo.References.Count != 1 ||
                signedXml.SignedInfo.References[0] is not Reference reference)
            {
                return SignatureVerificationResult.Invalid("signature.invalid_reference_count", "Signature must contain exactly one Reference.");
            }

            if (!string.Equals(reference.Uri, string.Empty, StringComparison.Ordinal))
            {
                return SignatureVerificationResult.Invalid("signature.disallowed_reference_uri", "Reference URI must be explicitly empty (URI=\"\").");
            }

            if (!string.Equals(reference.DigestMethod, SignedXml.XmlDsigSHA256Url, StringComparison.Ordinal))
            {
                return SignatureVerificationResult.Invalid("signature.disallowed_algorithm", "Reference digest method must be SHA-256.");
            }

            if (reference.TransformChain.Count != 2 ||
                reference.TransformChain[0] is not XmlDsigEnvelopedSignatureTransform ||
                reference.TransformChain[1] is not XmlDsigExcC14NTransform)
            {
                return SignatureVerificationResult.Invalid(
                    "signature.disallowed_transform",
                    "Reference transforms must strictly be enveloped-signature followed by exclusive C14N.");
            }

            if (!TryExtractSingleSigningCertificate(signedXml.KeyInfo, out var embeddedCert))
            {
                return SignatureVerificationResult.Invalid(
                    "signature.invalid_key_info",
                    "KeyInfo must contain exactly one X.509 certificate and no other key info clauses.");
            }

            using (embeddedCert)
            {
                var actualThumbprint = embeddedCert!.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();

                // Thumbprint equality MUST run in fixed time BEFORE calling CheckSignature.
                var expectedBytes = Encoding.ASCII.GetBytes(normalizedExpectedThumbprint);
                var actualBytes = Encoding.ASCII.GetBytes(actualThumbprint);
                if (expectedBytes.Length != actualBytes.Length ||
                    !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.thumbprint_mismatch",
                        "Signing certificate thumbprint does not match the expected certificate.");
                }

                using var rsaPublic = embeddedCert.GetRSAPublicKey();
                if (rsaPublic is null || rsaPublic.KeySize < MinimumRsaKeySizeBits)
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.weak_key",
                        $"Signing certificate must use RSA >= {MinimumRsaKeySizeBits} bits.");
                }

                var keyUsage = embeddedCert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
                if (keyUsage is not null && !keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.invalid_key_usage",
                        "Certificate key usage forbids digital signatures.");
                }

                var verifyUtc = verificationTime.UtcDateTime;
                if (verifyUtc < embeddedCert.NotBefore.ToUniversalTime())
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.certificate_not_yet_valid",
                        "Signing certificate is not yet valid.");
                }

                if (verifyUtc > embeddedCert.NotAfter.ToUniversalTime())
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.certificate_expired",
                        "Signing certificate has expired.");
                }

                // Verify cryptographic signature using public key ONLY (verifySignatureOnly: true guarantees
                // ZERO online certificate chain / OCSP / CRL / AIA network lookups).
                var cryptographicallyValid = signedXml.CheckSignature(embeddedCert, verifySignatureOnly: true);
                if (!cryptographicallyValid)
                {
                    return SignatureVerificationResult.Invalid(
                        "signature.invalid_signature",
                        "XMLDSig cryptographic signature or digest verification failed.");
                }

                return SignatureVerificationResult.Valid(actualThumbprint);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return SignatureVerificationResult.Invalid("signature.malformed", "XML Signature structure or encoding is malformed.");
        }
    }

    internal static SignatureVerificationResult? ValidateRawSignatureStructure(XmlElement signatureElement)
    {
        if (!HasOnlyXmlnsAttributes(signatureElement))
        {
            return SignatureVerificationResult.Invalid(
                "signature.malformed",
                "Signature element must not contain attributes other than namespace declarations.");
        }

        var directSigElements = CollectStrictElementChildren(signatureElement, out var badSigChild);
        if (badSigChild ||
            directSigElements.Count != 3 ||
            !IsDsigElement(directSigElements[0], "SignedInfo") ||
            !IsDsigElement(directSigElements[1], "SignatureValue") ||
            !IsDsigElement(directSigElements[2], "KeyInfo"))
        {
            return SignatureVerificationResult.Invalid(
                "signature.malformed",
                "Signature must contain strictly SignedInfo, SignatureValue, and KeyInfo elements in exact order.");
        }

        var signedInfo = directSigElements[0];
        var signedInfoChildren = CollectStrictElementChildren(signedInfo, out var badSignedInfoChild);
        if (badSignedInfoChild ||
            signedInfoChildren.Count < 3 ||
            !IsDsigElement(signedInfoChildren[0], "CanonicalizationMethod") ||
            !IsDsigElement(signedInfoChildren[1], "SignatureMethod"))
        {
            return SignatureVerificationResult.Invalid(
                "signature.malformed",
                "SignedInfo must contain strictly CanonicalizationMethod, SignatureMethod, and Reference elements.");
        }

        if (!string.Equals(signedInfoChildren[0].GetAttribute("Algorithm"), SignedXml.XmlDsigExcC14NTransformUrl, StringComparison.Ordinal))
        {
            return SignatureVerificationResult.Invalid("signature.disallowed_algorithm", "CanonicalizationMethod algorithm must be exclusive C14N.");
        }

        if (!string.Equals(signedInfoChildren[1].GetAttribute("Algorithm"), SignedXml.XmlDsigRSASHA256Url, StringComparison.Ordinal))
        {
            return SignatureVerificationResult.Invalid("signature.disallowed_algorithm", "SignatureMethod algorithm must be RSA-SHA256.");
        }

        if (signedInfoChildren.Count != 3 || !IsDsigElement(signedInfoChildren[2], "Reference"))
        {
            var onlyExtraReferences = signedInfoChildren.Skip(2).All(e => IsDsigElement(e, "Reference"));
            return onlyExtraReferences
                ? SignatureVerificationResult.Invalid("signature.invalid_reference_count", "SignedInfo must contain exactly one Reference element.")
                : SignatureVerificationResult.Invalid("signature.malformed", "SignedInfo contains unexpected child elements.");
        }

        var reference = signedInfoChildren[2];
        if (!reference.HasAttribute("URI") || !string.Equals(reference.GetAttribute("URI"), string.Empty, StringComparison.Ordinal))
        {
            return SignatureVerificationResult.Invalid("signature.disallowed_reference_uri", "Reference URI must be explicitly empty (URI=\"\").");
        }

        var referenceChildren = CollectStrictElementChildren(reference, out var badReferenceChild);
        if (badReferenceChild ||
            referenceChildren.Count != 3 ||
            !IsDsigElement(referenceChildren[0], "Transforms") ||
            !IsDsigElement(referenceChildren[1], "DigestMethod") ||
            !IsDsigElement(referenceChildren[2], "DigestValue"))
        {
            return SignatureVerificationResult.Invalid(
                "signature.malformed",
                "Reference must contain strictly Transforms, DigestMethod, and DigestValue elements.");
        }

        var transformChildElements = CollectStrictElementChildren(referenceChildren[0], out var badTransformChild);
        if (badTransformChild ||
            transformChildElements.Count != 2 ||
            transformChildElements.Any(e => !IsDsigElement(e, "Transform")))
        {
            return SignatureVerificationResult.Invalid("signature.disallowed_transform", "Reference Transforms must contain exactly two Transform elements.");
        }

        if (!string.Equals(transformChildElements[0].GetAttribute("Algorithm"), SignedXml.XmlDsigEnvelopedSignatureTransformUrl, StringComparison.Ordinal) ||
            !string.Equals(transformChildElements[1].GetAttribute("Algorithm"), SignedXml.XmlDsigExcC14NTransformUrl, StringComparison.Ordinal))
        {
            return SignatureVerificationResult.Invalid(
                "signature.disallowed_transform",
                "Reference transforms must strictly be enveloped-signature followed by exclusive C14N.");
        }

        if (!string.Equals(referenceChildren[1].GetAttribute("Algorithm"), SignedXml.XmlDsigSHA256Url, StringComparison.Ordinal))
        {
            return SignatureVerificationResult.Invalid("signature.disallowed_algorithm", "Reference DigestMethod algorithm must be SHA-256.");
        }

        if (!ContainsOnlyText(referenceChildren[2]))
        {
            return SignatureVerificationResult.Invalid("signature.malformed", "DigestValue element must contain text only.");
        }

        if (!ContainsOnlyText(directSigElements[1]))
        {
            return SignatureVerificationResult.Invalid("signature.malformed", "SignatureValue element must contain text only.");
        }

        var keyInfo = directSigElements[2];
        if (!HasOnlyXmlnsAttributes(keyInfo))
        {
            return SignatureVerificationResult.Invalid(
                "signature.invalid_key_info",
                "KeyInfo element must not contain non-namespace attributes.");
        }

        var keyInfoChildren = CollectStrictElementChildren(keyInfo, out var badKeyInfoChild);
        if (badKeyInfoChild ||
            keyInfoChildren.Count != 1 ||
            !IsDsigElement(keyInfoChildren[0], "X509Data"))
        {
            return SignatureVerificationResult.Invalid(
                "signature.invalid_key_info",
                "KeyInfo must contain strictly one X509Data element and no other nodes.");
        }

        var x509Data = keyInfoChildren[0];
        if (!HasOnlyXmlnsAttributes(x509Data))
        {
            return SignatureVerificationResult.Invalid(
                "signature.invalid_key_info",
                "X509Data element must not contain non-namespace attributes.");
        }

        var x509DataChildren = CollectStrictElementChildren(x509Data, out var badX509DataChild);
        if (badX509DataChild ||
            x509DataChildren.Count != 1 ||
            !IsDsigElement(x509DataChildren[0], "X509Certificate"))
        {
            return SignatureVerificationResult.Invalid(
                "signature.invalid_key_info",
                "X509Data must contain strictly one X509Certificate element and no other nodes.");
        }

        var x509Cert = x509DataChildren[0];
        if (!HasOnlyXmlnsAttributes(x509Cert) || !ContainsOnlyText(x509Cert))
        {
            return SignatureVerificationResult.Invalid(
                "signature.invalid_key_info",
                "X509Certificate element must contain only Base64 certificate text.");
        }

        return null;
    }

    private static bool HasOnlyXmlnsAttributes(XmlElement element)
    {
        foreach (XmlAttribute attr in element.Attributes)
        {
            var isXmlns =
                string.Equals(attr.NamespaceURI, "http://www.w3.org/2000/xmlns/", StringComparison.Ordinal) ||
                string.Equals(attr.Name, "xmlns", StringComparison.Ordinal) ||
                string.Equals(attr.Prefix, "xmlns", StringComparison.Ordinal);
            if (!isXmlns)
            {
                return false;
            }
        }

        return true;
    }

    private static List<XmlElement> CollectStrictElementChildren(XmlElement parent, out bool errorOnBadChild)
    {
        errorOnBadChild = false;
        var elements = new List<XmlElement>();
        foreach (XmlNode child in parent.ChildNodes)
        {
            switch (child)
            {
                case XmlElement element:
                    elements.Add(element);
                    break;
                case XmlWhitespace:
                case XmlSignificantWhitespace:
                    break;
                case XmlText text when string.IsNullOrWhiteSpace(text.Value):
                    break;
                default:
                    errorOnBadChild = true;
                    return elements;
            }
        }

        return elements;
    }

    private static bool ContainsOnlyText(XmlElement element)
    {
        foreach (XmlNode child in element.ChildNodes)
        {
            if (child.NodeType is not (XmlNodeType.Text or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsDsigElement(XmlElement element, string localName)
        => string.Equals(element.NamespaceURI, SignedXml.XmlDsigNamespaceUrl, StringComparison.Ordinal) &&
           string.Equals(element.LocalName, localName, StringComparison.Ordinal);

    private static bool TryExtractSingleSigningCertificate(KeyInfo? keyInfo, out X509Certificate2? certificate)
    {
        certificate = null;
        if (keyInfo is null || keyInfo.Count != 1)
        {
            return false;
        }

        var enumerator = keyInfo.GetEnumerator();
        if (!enumerator.MoveNext() || enumerator.Current is not KeyInfoX509Data x509Data)
        {
            return false;
        }

        if (x509Data.Certificates is null || x509Data.Certificates.Count != 1 ||
            x509Data.Certificates[0] is not X509Certificate rawCert)
        {
            return false;
        }

        if ((x509Data.CRL is not null && x509Data.CRL.Length > 0) ||
            (x509Data.SubjectNames is not null && x509Data.SubjectNames.Count > 0) ||
            (x509Data.SubjectKeyIds is not null && x509Data.SubjectKeyIds.Count > 0) ||
            (x509Data.IssuerSerials is not null && x509Data.IssuerSerials.Count > 0))
        {
            return false;
        }

        certificate = X509CertificateLoader.LoadCertificate(rawCert.GetRawCertData());
        return true;
    }

    private static bool IsAsciiHex(string value)
    {
        foreach (var c in value)
        {
            var isHex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F') || (c >= 'a' && c <= 'f');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }
}
