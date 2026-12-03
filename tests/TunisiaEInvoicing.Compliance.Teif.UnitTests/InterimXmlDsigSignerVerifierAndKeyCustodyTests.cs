namespace TunisiaEInvoicing.Compliance.Teif.UnitTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using Xunit;

public sealed class InterimXmlDsigSignerVerifierAndKeyCustodyTests
{
    private sealed class MutableSystemClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private static TeifInvoiceModel SampleModel() => new(
        Number: "FAC-2026-000123",
        Kind: TeifDocumentKind.Invoice,
        IssueDate: new DateOnly(2026, 7, 10),
        OriginalInvoiceNumber: null,
        Currency: "TND",
        Supplier: new TeifSupplierModel("1234567/A/A/M/000", "Issuer Co", "Tunis"),
        Customer: new TeifCustomerModel("Customer Co", "Sfax", "7654321/B/B/M/000"),
        Lines: [new TeifInvoiceLineModel("Software License", 1m, 500m, 0.19m, 500m, 95m)],
        VatSummaries: [new TeifVatSummaryModel(0.19m, 500m, 95m)],
        Totals: new TeifInvoiceTotalsModel(500m, 95m, 1m, 596m),
        ContentHash: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
        ContentHashFormatVersion: "V2");

    private static byte[] SerializeSample() => new PlaceholderTeifXmlSerializer().Serialize(SampleModel());

    private static X509Certificate2 CreateSelfSignedCert(
        string subject,
        int rsaBits = 2048,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null,
        X509KeyUsageFlags? keyUsage = X509KeyUsageFlags.DigitalSignature)
    {
        var now = DateTimeOffset.UtcNow;
        using var rsa = RSA.Create(rsaBits);
        var req = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (keyUsage.HasValue)
        {
            req.CertificateExtensions.Add(new X509KeyUsageExtension(keyUsage.Value, critical: true));
        }

        using var cert = req.CreateSelfSigned(notBefore ?? now.AddHours(-1), notAfter ?? now.AddDays(30));
        var pfx = cert.Export(X509ContentType.Pfx, "test-pw");
        return X509CertificateLoader.LoadPkcs12(pfx, "test-pw", X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
    }

    [Fact]
    public void SignThenVerify_Succeeds_AndTamperingOneCharacterOrDigestFails()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        var devProvider = new DevelopmentSelfSignedKeyProvider(clock, NullLogger<DevelopmentSelfSignedKeyProvider>.Instance);

        using var material = devProvider.GetSigningKey(Guid.NewGuid());
        var unsigned = SerializeSample();
        var signed = signer.Sign(unsigned, material);

        var ok = verifier.Verify(signed, material.CertificateThumbprint);
        Assert.True(ok.IsValid);
        Assert.Equal(material.CertificateThumbprint, ok.SignerThumbprint);

        // Tamper 1 character in a signed value
        var signedText = Encoding.UTF8.GetString(signed);
        var tamperedValue = signedText.Replace("500.000", "500.001", StringComparison.Ordinal);
        var tamperedValueResult = verifier.Verify(Encoding.UTF8.GetBytes(tamperedValue), material.CertificateThumbprint);
        Assert.False(tamperedValueResult.IsValid);
        Assert.Equal("signature.invalid_signature", tamperedValueResult.ErrorCode);

        // Tamper digest value inside Reference
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(signedText);
        var digestNode = doc.GetElementsByTagName("DigestValue", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var origDigest = digestNode.InnerText;
        digestNode.InnerText = (origDigest[0] == 'A' ? 'B' : 'A') + origDigest[1..];
        var tamperedDigestResult = verifier.Verify(Encoding.UTF8.GetBytes(doc.OuterXml), material.CertificateThumbprint);
        Assert.False(tamperedDigestResult.IsValid);
        Assert.Equal("signature.invalid_signature", tamperedDigestResult.ErrorCode);
    }

    [Fact]
    public void Verifier_TwoSignatureElements_Fails()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        var devProvider = new DevelopmentSelfSignedKeyProvider(clock, NullLogger<DevelopmentSelfSignedKeyProvider>.Instance);

        using var material = devProvider.GetSigningKey(Guid.NewGuid());
        var signed = signer.Sign(SerializeSample(), material);
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signed));

        // Inject a second Signature inside <ds:Object> of the first Signature so EnvelopedSignatureTransform
        // alone would still pass CheckSignature unless Signature.Count == 1 is enforced.
        var sig = (XmlElement)doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var objEl = doc.CreateElement("Object", SignedXml.XmlDsigNamespaceUrl);
        objEl.AppendChild(sig.CloneNode(deep: true));
        sig.AppendChild(objEl);

        var nestedDupResult = verifier.Verify(Encoding.UTF8.GetBytes(doc.OuterXml), material.CertificateThumbprint);
        Assert.False(nestedDupResult.IsValid);
        Assert.Equal("signature.invalid_count", nestedDupResult.ErrorCode);

        // Also inject a sibling second Signature at document root
        var siblingDoc = new XmlDocument { PreserveWhitespace = true };
        siblingDoc.LoadXml(Encoding.UTF8.GetString(signed));
        var siblingSig = (XmlElement)siblingDoc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        siblingDoc.DocumentElement!.AppendChild(siblingSig.CloneNode(deep: true));

        var siblingDupResult = verifier.Verify(Encoding.UTF8.GetBytes(siblingDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(siblingDupResult.IsValid);
        Assert.Equal("signature.invalid_count", siblingDupResult.ErrorCode);
    }

    [Fact]
    public void Verifier_NonEmptyReferenceUri_OrOmittedUri_AndDisallowedXsltTransform_Fail()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Test Signer");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signed = signer.Sign(SerializeSample(), material);
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signed));

        // 1. Non-empty URI="#body"
        var nonEmptyDoc = (XmlDocument)doc.CloneNode(true);
        var refEl = (XmlElement)nonEmptyDoc.GetElementsByTagName("Reference", SignedXml.XmlDsigNamespaceUrl)[0]!;
        refEl.SetAttribute("URI", "#body");
        var resNonEmpty = verifier.Verify(Encoding.UTF8.GetBytes(nonEmptyDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(resNonEmpty.IsValid);
        Assert.Equal("signature.disallowed_reference_uri", resNonEmpty.ErrorCode);

        // 2. Omitted URI attribute completely
        var noUriDoc = (XmlDocument)doc.CloneNode(true);
        var refNoUri = (XmlElement)noUriDoc.GetElementsByTagName("Reference", SignedXml.XmlDsigNamespaceUrl)[0]!;
        refNoUri.RemoveAttribute("URI");
        var resNoUri = verifier.Verify(Encoding.UTF8.GetBytes(noUriDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(resNoUri.IsValid);
        Assert.Equal("signature.disallowed_reference_uri", resNoUri.ErrorCode);

        // 3. XSLT transform inserted
        var xsltDoc = (XmlDocument)doc.CloneNode(true);
        var transformsEl = (XmlElement)xsltDoc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var xsltTransform = xsltDoc.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
        xsltTransform.SetAttribute("Algorithm", "http://www.w3.org/TR/1999/REC-xslt-19991116");
        transformsEl.AppendChild(xsltTransform);
        var resXslt = verifier.Verify(Encoding.UTF8.GetBytes(xsltDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(resXslt.IsValid);
        Assert.Equal("signature.disallowed_transform", resXslt.ErrorCode);
    }

    [Fact]
    public void VerifierValidatorAndSerializerParse_RejectDoctypeAndXxeWithoutOutboundNetworkCall()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=XXE Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedBytes = signer.Sign(SerializeSample(), material);
        var signedXmlText = Encoding.UTF8.GetString(signedBytes);
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        var bodyWithoutDecl = signedXmlText[declaration.Length..];

        // Listen on loopback TCP port to verify ZERO outbound resolver connections ever occur.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var xxePayload =
            $"{declaration}<!DOCTYPE PlaceholderTeifInvoice [ <!ENTITY xxe SYSTEM \"http://127.0.0.1:{port}/xxe.dtd\"> ]>{bodyWithoutDecl}";
        var xxeBytes = Encoding.UTF8.GetBytes(xxePayload);

        // 1. Verifier rejects DOCTYPE/XXE
        var verifyResult = verifier.Verify(xxeBytes, material.CertificateThumbprint);
        Assert.False(verifyResult.IsValid);
        Assert.Equal("xml.dtd_prohibited", verifyResult.ErrorCode);

        // 2. Schema validator rejects DOCTYPE/XXE
        var schemaResult = validator.Validate(xxeBytes);
        Assert.False(schemaResult.IsValid);
        Assert.Contains(schemaResult.Errors, e => e.Code == "xml.dtd_prohibited");

        // 3. Serializer's parse path rejects DOCTYPE/XXE via structural DocumentType detection
        var parseEx = Assert.Throws<XmlPayloadSecurityException>(() => PlaceholderTeifXmlSerializer.Deserialize(xxeBytes));
        Assert.Equal("xml.dtd_prohibited", parseEx.Code);

        // Confirm zero connections arrived at loopback listener
        Assert.False(listener.Pending());
    }

    [Fact]
    public void Verifier_SignatureWrappingAttempts_Fail()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Wrapping Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedText = Encoding.UTF8.GetString(signer.Sign(SerializeSample(), material));
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(signedText);

        // Attempt 1: wrap authentic signed content + Signature inside another element while changing visible totals
        var sig = (XmlElement)doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var wrapperDoc = new XmlDocument { PreserveWhitespace = true };
        wrapperDoc.LoadXml(signedText.Replace("<totalPayable>596.000</totalPayable>", "<totalPayable>999.000</totalPayable>", StringComparison.Ordinal));
        var origSig = wrapperDoc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        origSig.ParentNode!.RemoveChild(origSig);

        var wrapperEl = wrapperDoc.CreateElement("wrappedSignedNode", "urn:example:einvoicing:placeholder:v0");
        wrapperEl.AppendChild(wrapperDoc.ImportNode(doc.DocumentElement!, deep: true));
        wrapperDoc.DocumentElement!.AppendChild(wrapperEl);

        var wrappedResult = verifier.Verify(Encoding.UTF8.GetBytes(wrapperDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(wrappedResult.IsValid);

        // Attempt 2: move Signature inside a child container under DocumentElement
        var nestedDoc = new XmlDocument { PreserveWhitespace = true };
        nestedDoc.LoadXml(signedText);
        var sigToMove = nestedDoc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        nestedDoc.DocumentElement!.RemoveChild(sigToMove);
        var integrityNode = nestedDoc.GetElementsByTagName("integrity", "urn:example:einvoicing:placeholder:v0")[0]!;
        integrityNode.AppendChild(sigToMove);

        var movedResult = verifier.Verify(Encoding.UTF8.GetBytes(nestedDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(movedResult.IsValid);
        Assert.Equal("signature.wrapping_detected", movedResult.ErrorCode);
    }

    [Fact]
    public void Verifier_WrongTenantCertificateThumbprint_Fails()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        var devProvider = new DevelopmentSelfSignedKeyProvider(clock, NullLogger<DevelopmentSelfSignedKeyProvider>.Instance);

        using var tenantAMaterial = devProvider.GetSigningKey(Guid.NewGuid());
        using var tenantBMaterial = devProvider.GetSigningKey(Guid.NewGuid());

        // Document validly signed by Tenant B must fail verification when Tenant A's thumbprint is expected.
        var signedByB = signer.Sign(SerializeSample(), tenantBMaterial);
        var result = verifier.Verify(signedByB, tenantAMaterial.CertificateThumbprint);

        Assert.False(result.IsValid);
        Assert.Equal("signature.thumbprint_mismatch", result.ErrorCode);
    }

    [Fact]
    public void SignerAndVerifier_ExpiredAndNotYetValidCertificates_FailAgainstFakeClock()
    {
        var validStart = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var validEnd = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
        using var cert = CreateSelfSignedCert("CN=Time Window Test", notBefore: validStart, notAfter: validEnd);
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var clock = new MutableSystemClock(new DateTimeOffset(2026, 6, 15, 0, 0, 0, TimeSpan.Zero));
        var validator = new PlaceholderTeifSchemaValidator();
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);

        // Sign cleanly within validity window
        var signedBytes = signer.Sign(SerializeSample(), material);

        // Move fake clock past expiration -> Verifier and Signer reject
        clock.UtcNow = validEnd.AddMinutes(1);
        var expiredVerify = verifier.Verify(signedBytes, material.CertificateThumbprint);
        Assert.False(expiredVerify.IsValid);
        Assert.Equal("signature.certificate_expired", expiredVerify.ErrorCode);
        Assert.Throws<CryptographicException>(() => signer.Sign(SerializeSample(), material));

        // Move fake clock before NotBefore -> Verifier and Signer reject
        clock.UtcNow = validStart.AddMinutes(-1);
        var futureVerify = verifier.Verify(signedBytes, material.CertificateThumbprint);
        Assert.False(futureVerify.IsValid);
        Assert.Equal("signature.certificate_not_yet_valid", futureVerify.ErrorCode);
        Assert.Throws<CryptographicException>(() => signer.Sign(SerializeSample(), material));
    }

    [Fact]
    public void Signer_RejectsRsa1024_CertificateWithoutPrivateKey_AndDisallowedKeyUsage()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);

        // 1. RSA 1024 rejected
        using var weakCert = CreateSelfSignedCert("CN=Weak RSA 1024", rsaBits: 1024);
        using var weakMaterial = new SigningMaterial(weakCert, SignerKind.Issuer);
        Assert.Throws<CryptographicException>(() => signer.Sign(SerializeSample(), weakMaterial));

        // 2. Certificate without private key rejected by SigningMaterial
        using var fullCert = CreateSelfSignedCert("CN=Public Only", rsaBits: 2048);
        using var publicOnly = X509CertificateLoader.LoadCertificate(fullCert.RawData);
        Assert.Throws<ArgumentException>(() => new SigningMaterial(publicOnly, SignerKind.Issuer));

        // 3. KeyUsage omitting DigitalSignature rejected by Signer
        using var wrongUsageCert = CreateSelfSignedCert("CN=Encipher Only", rsaBits: 2048, keyUsage: X509KeyUsageFlags.KeyEncipherment);
        using var wrongUsageMaterial = new SigningMaterial(wrongUsageCert, SignerKind.Issuer);
        Assert.Throws<CryptographicException>(() => signer.Sign(SerializeSample(), wrongUsageMaterial));
    }

    [Fact]
    public void SigningMaterial_ToStringAndJsonSerialization_NeverExposeKeyMaterialOrRawCertBytes()
    {
        using var cert = CreateSelfSignedCert("CN=CN-SENSITIVE-SUBJECT", rsaBits: 2048);
        using var material = new SigningMaterial(cert, SignerKind.AuthorisedPerson);

        var certBase64Prefix = Convert.ToBase64String(cert.RawData)[..24];
        var str = material.ToString();
        var json = JsonSerializer.Serialize(material);

        Assert.Contains(material.CertificateThumbprint, str, StringComparison.Ordinal);
        Assert.Contains("AuthorisedPerson", str, StringComparison.Ordinal);
        Assert.DoesNotContain(certBase64Prefix, str, StringComparison.Ordinal);
        Assert.DoesNotContain("-----BEGIN", str, StringComparison.Ordinal);

        Assert.Contains(material.CertificateThumbprint, json, StringComparison.Ordinal);
        Assert.DoesNotContain(certBase64Prefix, json, StringComparison.Ordinal);
        Assert.DoesNotContain("RawData", json, StringComparison.Ordinal);
    }

    [Fact]
    public void DevelopmentSelfSignedKeyProvider_GeneratesRsa3072CachedPerTenant_AndSurvivesMaterialDisposal()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var provider = new DevelopmentSelfSignedKeyProvider(clock, NullLogger<DevelopmentSelfSignedKeyProvider>.Instance);
        var tenantId = Guid.NewGuid();
        var otherTenantId = Guid.NewGuid();

        string thumb1;
        using (var first = provider.GetSigningKey(tenantId))
        {
            Assert.Equal($"CN=DEV ONLY - not for production - {tenantId:D}", first.Certificate.Subject);
            Assert.Equal(SignerKind.Issuer, first.SignerKind);
            using var rsa = first.Certificate.GetRSAPublicKey();
            Assert.NotNull(rsa);
            Assert.Equal(3072, rsa.KeySize);
            thumb1 = first.CertificateThumbprint;
        }

        // Disposing first SigningMaterial must NOT break cached process-lifetime dev key
        using var second = provider.GetSigningKey(tenantId);
        Assert.Equal(thumb1, second.CertificateThumbprint);
        Assert.True(second.Certificate.HasPrivateKey);

        using var other = provider.GetSigningKey(otherTenantId);
        Assert.NotEqual(thumb1, other.CertificateThumbprint);
    }

    [Fact]
    public void ConfiguredPfxKeyProvider_LoadsConfiguredPfx_ReadsPasswordEnvVarPerCall_AndFailsClosedWhenMissingOrInvalid()
    {
        var tenantId = Guid.NewGuid();
        var unconfiguredTenantId = Guid.NewGuid();
        const string pfxPassword = "PfxSecret!UnitTest#2026";
        var tempDir = Path.Combine(Path.GetTempPath(), $"teif-key-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var pfxPath = Path.Combine(tempDir, "tenant-signing-cert.pfx");

        try
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest($"CN=Authorised Signer {tenantId:D}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
            var now = DateTimeOffset.UtcNow;
            using var created = req.CreateSelfSigned(now.AddHours(-1), now.AddDays(30));
            File.WriteAllBytes(pfxPath, created.Export(X509ContentType.Pfx, pfxPassword));
            var expectedThumbprint = created.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    [$"Signing:Keys:{tenantId:D}:PfxPath"] = pfxPath,
                    [$"Signing:Keys:{tenantId:D}:PfxPasswordEnvironmentVariable"] = "TEST_SIGNING_PFX_PWD",
                    [$"Signing:Keys:{tenantId:D}:SignerKind"] = "AuthorisedPerson"
                })
                .Build();

            string? currentEnvPassword = pfxPassword;
            var clock = new MutableSystemClock(now);
            var provider = new ConfiguredPfxKeyProvider(
                config,
                clock,
                varName => varName == "TEST_SIGNING_PFX_PWD" ? currentEnvPassword : null);

            using (var mat = provider.GetSigningKey(tenantId))
            {
                Assert.Equal(SignerKind.AuthorisedPerson, mat.SignerKind);
                Assert.Equal(expectedThumbprint, mat.CertificateThumbprint);
                Assert.True(mat.Certificate.HasPrivateKey);
            }

            // Password was NOT cached: removing env var value causes immediate fail-closed SigningKeyUnavailableException
            currentEnvPassword = null;
            var missingEnvEx = Assert.Throws<SigningKeyUnavailableException>(() => provider.GetSigningKey(tenantId));
            Assert.Equal("signing.key_unavailable", missingEnvEx.Code);
            Assert.DoesNotContain(pfxPath, missingEnvEx.Message, StringComparison.Ordinal);

            // Unconfigured tenant fails closed
            var unconfiguredEx = Assert.Throws<SigningKeyUnavailableException>(() => provider.GetSigningKey(unconfiguredTenantId));
            Assert.Equal("signing.key_unavailable", unconfiguredEx.Code);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Verifier_DisallowedTransformsAndAlgorithms_RejectedBeforeLoadXml()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var cleanVerifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, cleanVerifier);
        using var cert = CreateSelfSignedCert("CN=Transform AllowList Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedBytes = signer.Sign(SerializeSample(), material);
        var baseDoc = new XmlDocument { PreserveWhitespace = true };
        baseDoc.LoadXml(Encoding.UTF8.GetString(signedBytes));

        void AssertDisallowedTransformBeforeLoadXml(Action<XmlDocument> mutate)
        {
            var mutated = (XmlDocument)baseDoc.CloneNode(true);
            mutate(mutated);
            var loadXmlCalled = false;
            var guardedVerifier = new InterimXmlDsigInvoiceSignatureVerifier(
                clock,
                validator,
                (sx, el) =>
                {
                    loadXmlCalled = true;
                    sx.LoadXml(el);
                });

            var result = guardedVerifier.Verify(Encoding.UTF8.GetBytes(mutated.OuterXml), material.CertificateThumbprint);
            Assert.False(result.IsValid);
            Assert.Equal("signature.disallowed_transform", result.ErrorCode);
            Assert.False(loadXmlCalled);
        }

        // XSLT transform
        AssertDisallowedTransformBeforeLoadXml(doc =>
        {
            var transforms = (XmlElement)doc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
            var extra = doc.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
            extra.SetAttribute("Algorithm", "http://www.w3.org/TR/1999/REC-xslt-19991116");
            transforms.AppendChild(extra);
        });

        // XPath transform
        AssertDisallowedTransformBeforeLoadXml(doc =>
        {
            var transforms = (XmlElement)doc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
            var extra = doc.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
            extra.SetAttribute("Algorithm", SignedXml.XmlDsigXPathTransformUrl);
            transforms.AppendChild(extra);
        });

        // Base64 transform
        AssertDisallowedTransformBeforeLoadXml(doc =>
        {
            var transforms = (XmlElement)doc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
            var extra = doc.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
            extra.SetAttribute("Algorithm", SignedXml.XmlDsigBase64TransformUrl);
            transforms.AppendChild(extra);
        });

        // 3rd transform appended (even an allow-listed ExcC14N URI)
        AssertDisallowedTransformBeforeLoadXml(doc =>
        {
            var transforms = (XmlElement)doc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
            var extra = doc.CreateElement("Transform", SignedXml.XmlDsigNamespaceUrl);
            extra.SetAttribute("Algorithm", SignedXml.XmlDsigExcC14NTransformUrl);
            transforms.AppendChild(extra);
        });

        // Wrong order: [ExcC14N, EnvelopedSignature] instead of [EnvelopedSignature, ExcC14N]
        AssertDisallowedTransformBeforeLoadXml(doc =>
        {
            var transforms = (XmlElement)doc.GetElementsByTagName("Transforms", SignedXml.XmlDsigNamespaceUrl)[0]!;
            var nodes = transforms.GetElementsByTagName("Transform", SignedXml.XmlDsigNamespaceUrl);
            ((XmlElement)nodes[0]!).SetAttribute("Algorithm", SignedXml.XmlDsigExcC14NTransformUrl);
            ((XmlElement)nodes[1]!).SetAttribute("Algorithm", SignedXml.XmlDsigEnvelopedSignatureTransformUrl);
        });

        // Disallowed CanonicalizationMethod URI must also be rejected before LoadXml
        var badC14nDoc = (XmlDocument)baseDoc.CloneNode(true);
        ((XmlElement)badC14nDoc.GetElementsByTagName("CanonicalizationMethod", SignedXml.XmlDsigNamespaceUrl)[0]!)
            .SetAttribute("Algorithm", "http://example.invalid/custom-c14n");
        var loadCalledForAlg = false;
        var algVerifier = new InterimXmlDsigInvoiceSignatureVerifier(
            clock,
            validator,
            (sx, el) =>
            {
                loadCalledForAlg = true;
                sx.LoadXml(el);
            });
        var c14nResult = algVerifier.Verify(Encoding.UTF8.GetBytes(badC14nDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(c14nResult.IsValid);
        Assert.Equal("signature.disallowed_algorithm", c14nResult.ErrorCode);
        Assert.False(loadCalledForAlg);
    }

    private static (byte[] SignedBytes, string Thumbprint, IInvoiceSigner Signer, MutableSystemClock Clock, PlaceholderTeifSchemaValidator Validator) CreateSignedSampleForMutation()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var validator = new PlaceholderTeifSchemaValidator();
        var cleanVerifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, validator);
        var signer = new InterimXmlDsigInvoiceSigner(clock, cleanVerifier);
        using var cert = CreateSelfSignedCert("CN=Signature Hardening Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);
        var signedBytes = signer.Sign(SerializeSample(), material);
        return (signedBytes, material.CertificateThumbprint, signer, clock, validator);
    }

    private static SignatureVerificationResult VerifyWithLoadXmlSpy(
        MutableSystemClock clock,
        PlaceholderTeifSchemaValidator validator,
        byte[] xmlBytes,
        string thumbprint,
        out bool loadXmlCalled)
    {
        var called = false;
        var guarded = new InterimXmlDsigInvoiceSignatureVerifier(
            clock,
            validator,
            (sx, el) =>
            {
                called = true;
                sx.LoadXml(el);
            });
        var result = guarded.Verify(xmlBytes, thumbprint);
        loadXmlCalled = called;
        return result;
    }

    [Fact]
    public void Verifier_InjectedDsObjectInsideSignature_FailsBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signedBytes));
        var sig = (XmlElement)doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var objEl = doc.CreateElement("ds", "Object", SignedXml.XmlDsigNamespaceUrl);
        objEl.InnerText = "junk";
        sig.AppendChild(objEl);

        var result = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(doc.OuterXml), thumbprint, out var loadXmlCalled);
        Assert.False(result.IsValid);
        Assert.Equal("signature.malformed", result.ErrorCode);
        Assert.False(loadXmlCalled);
    }

    [Fact]
    public void Verifier_InjectedExtraElementInKeyInfo_FailsBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signedBytes));
        var keyInfo = (XmlElement)doc.GetElementsByTagName("KeyInfo", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var extraKeyName = doc.CreateElement("KeyName", SignedXml.XmlDsigNamespaceUrl);
        extraKeyName.InnerText = "unsigned-rogue-key";
        keyInfo.AppendChild(extraKeyName);

        var result = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(doc.OuterXml), thumbprint, out var loadXmlCalled);
        Assert.False(result.IsValid);
        Assert.Equal("signature.invalid_key_info", result.ErrorCode);
        Assert.False(loadXmlCalled);
    }

    [Fact]
    public void Verifier_InjectedX509DigestInX509Data_FailsBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signedBytes));
        var x509Data = (XmlElement)doc.GetElementsByTagName("X509Data", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var digestEl = doc.CreateElement("dsig11", "X509Digest", "http://www.w3.org/2009/xmldsig11#");
        digestEl.SetAttribute("Algorithm", "http://www.w3.org/2001/04/xmlenc#sha256");
        digestEl.InnerText = Convert.ToBase64String(new byte[32]);
        x509Data.AppendChild(digestEl);

        var result = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(doc.OuterXml), thumbprint, out var loadXmlCalled);
        Assert.False(result.IsValid);
        Assert.Equal("signature.invalid_key_info", result.ErrorCode);
        Assert.False(loadXmlCalled);
    }

    [Fact]
    public void Verifier_NonXmlnsAttributeOnSignature_FailsBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signedBytes));
        var sig = (XmlElement)doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        sig.SetAttribute("Id", "unsigned-attribute");

        var result = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(doc.OuterXml), thumbprint, out var loadXmlCalled);
        Assert.False(result.IsValid);
        Assert.Equal("signature.malformed", result.ErrorCode);
        Assert.False(loadXmlCalled);
    }

    [Fact]
    public void Verifier_CommentInsideSignature_FailsBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(Encoding.UTF8.GetString(signedBytes));
        var sig = (XmlElement)doc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        sig.AppendChild(doc.CreateComment("unsigned comment inside Signature"));

        var result = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(doc.OuterXml), thumbprint, out var loadXmlCalled);
        Assert.False(result.IsValid);
        Assert.Equal("xml.comments_prohibited", result.ErrorCode);
        Assert.False(loadXmlCalled);
    }

    [Fact]
    public void Verifier_NonWhitespaceTextAndReorderedChildrenInsideSignature_FailBeforeLoadXml()
    {
        var (signedBytes, thumbprint, _, clock, validator) = CreateSignedSampleForMutation();
        var baseDoc = new XmlDocument { PreserveWhitespace = true };
        baseDoc.LoadXml(Encoding.UTF8.GetString(signedBytes));

        // 1. Non-whitespace text node inside Signature
        var textDoc = (XmlDocument)baseDoc.CloneNode(true);
        var textSig = (XmlElement)textDoc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        textSig.AppendChild(textDoc.CreateTextNode("unsigned-text"));
        var textResult = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(textDoc.OuterXml), thumbprint, out var loadCalledForText);
        Assert.False(textResult.IsValid);
        Assert.Equal("signature.malformed", textResult.ErrorCode);
        Assert.False(loadCalledForText);

        // 2. Wrong child order (KeyInfo before SignedInfo)
        var orderDoc = (XmlDocument)baseDoc.CloneNode(true);
        var orderSig = (XmlElement)orderDoc.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        var keyInfo = orderDoc.GetElementsByTagName("KeyInfo", SignedXml.XmlDsigNamespaceUrl)[0]!;
        orderSig.RemoveChild(keyInfo);
        orderSig.PrependChild(keyInfo);
        var orderResult = VerifyWithLoadXmlSpy(clock, validator, Encoding.UTF8.GetBytes(orderDoc.OuterXml), thumbprint, out var loadCalledForOrder);
        Assert.False(orderResult.IsValid);
        Assert.Equal("signature.malformed", orderResult.ErrorCode);
        Assert.False(loadCalledForOrder);
    }

    [Fact]
    public void Verifier_ArchivedDocumentWithVerificationTime_SucceedsAfterCertExpiry_AndFailsOutsideWindow()
    {
        var validStart = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var validEnd = new DateTimeOffset(2026, 6, 30, 0, 0, 0, TimeSpan.Zero);
        var signedAt = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        using var cert = CreateSelfSignedCert("CN=Archived Doc Test", notBefore: validStart, notAfter: validEnd);
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var clock = new MutableSystemClock(signedAt);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        var signedBytes = signer.Sign(SerializeSample(), material);

        // Move wall clock well past certificate expiration (e.g., archiving 6 months later)
        clock.UtcNow = validEnd.AddDays(180);

        // Current-time overload fails with expired certificate
        var currentResult = verifier.Verify(signedBytes, material.CertificateThumbprint);
        Assert.False(currentResult.IsValid);
        Assert.Equal("signature.certificate_expired", currentResult.ErrorCode);

        // Archived verification using persisted signedAt succeeds!
        var archivedResult = verifier.Verify(signedBytes, material.CertificateThumbprint, signedAt);
        Assert.True(archivedResult.IsValid);
        Assert.Equal(material.CertificateThumbprint, archivedResult.SignerThumbprint);

        // Verification time outside cert validity window fails even with explicit verificationTime
        var beforeResult = verifier.Verify(signedBytes, material.CertificateThumbprint, validStart.AddSeconds(-1));
        Assert.False(beforeResult.IsValid);
        Assert.Equal("signature.certificate_not_yet_valid", beforeResult.ErrorCode);

        var afterResult = verifier.Verify(signedBytes, material.CertificateThumbprint, validEnd.AddSeconds(1));
        Assert.False(afterResult.IsValid);
        Assert.Equal("signature.certificate_expired", afterResult.ErrorCode);
    }

    [Fact]
    public void Verifier_MalformedInputs_NeverThrowAndReturnTypedFailure()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Malformed Inputs Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedText = Encoding.UTF8.GetString(signer.Sign(SerializeSample(), material));
        var baseDoc = new XmlDocument { PreserveWhitespace = true };
        baseDoc.LoadXml(signedText);

        // 1. Invalid base64 in SignatureValue (would raise FormatException inside SignedXml)
        var badSigValDoc = (XmlDocument)baseDoc.CloneNode(true);
        badSigValDoc.GetElementsByTagName("SignatureValue", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerText = "!!!not-base64!!!";
        var badSigValRes = verifier.Verify(Encoding.UTF8.GetBytes(badSigValDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(badSigValRes.IsValid);
        Assert.Equal("signature.malformed", badSigValRes.ErrorCode);

        // 2. Invalid base64 in DigestValue
        var badDigestValDoc = (XmlDocument)baseDoc.CloneNode(true);
        badDigestValDoc.GetElementsByTagName("DigestValue", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerText = "!!!not-base64!!!";
        var badDigestValRes = verifier.Verify(Encoding.UTF8.GetBytes(badDigestValDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(badDigestValRes.IsValid);
        Assert.Equal("signature.malformed", badDigestValRes.ErrorCode);

        // 3. Invalid base64 in X509Certificate
        var badCertDoc = (XmlDocument)baseDoc.CloneNode(true);
        badCertDoc.GetElementsByTagName("X509Certificate", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerText = "!!!not-base64!!!";
        var badCertRes = verifier.Verify(Encoding.UTF8.GetBytes(badCertDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(badCertRes.IsValid);
        Assert.True(badCertRes.ErrorCode is "signature.invalid_key_info" or "signature.malformed");

        // 4. Missing SignedInfo
        var noSignedInfoDoc = (XmlDocument)baseDoc.CloneNode(true);
        var signedInfo = noSignedInfoDoc.GetElementsByTagName("SignedInfo", SignedXml.XmlDsigNamespaceUrl)[0]!;
        signedInfo.ParentNode!.RemoveChild(signedInfo);
        var noSignedInfoRes = verifier.Verify(Encoding.UTF8.GetBytes(noSignedInfoDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(noSignedInfoRes.IsValid);
        Assert.Equal("signature.malformed", noSignedInfoRes.ErrorCode);

        // 5. Empty KeyInfo
        var emptyKeyInfoDoc = (XmlDocument)baseDoc.CloneNode(true);
        emptyKeyInfoDoc.GetElementsByTagName("KeyInfo", SignedXml.XmlDsigNamespaceUrl)[0]!.InnerXml = string.Empty;
        var emptyKeyInfoRes = verifier.Verify(Encoding.UTF8.GetBytes(emptyKeyInfoDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(emptyKeyInfoRes.IsValid);
        Assert.Equal("signature.invalid_key_info", emptyKeyInfoRes.ErrorCode);

        // 6. KeyInfo with non-X509 clause
        var nonX509KeyInfoDoc = (XmlDocument)baseDoc.CloneNode(true);
        var keyInfoEl = (XmlElement)nonX509KeyInfoDoc.GetElementsByTagName("KeyInfo", SignedXml.XmlDsigNamespaceUrl)[0]!;
        keyInfoEl.InnerXml = string.Empty;
        var keyName = nonX509KeyInfoDoc.CreateElement("KeyName", SignedXml.XmlDsigNamespaceUrl);
        keyName.InnerText = "rogue-key";
        keyInfoEl.AppendChild(keyName);
        var nonX509Res = verifier.Verify(Encoding.UTF8.GetBytes(nonX509KeyInfoDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(nonX509Res.IsValid);
        Assert.Equal("signature.invalid_key_info", nonX509Res.ErrorCode);

        // 7. Unknown SignatureMethod URI
        var badSigMethodDoc = (XmlDocument)baseDoc.CloneNode(true);
        ((XmlElement)badSigMethodDoc.GetElementsByTagName("SignatureMethod", SignedXml.XmlDsigNamespaceUrl)[0]!)
            .SetAttribute("Algorithm", "http://example.invalid/unknown-sig");
        var badSigMethodRes = verifier.Verify(Encoding.UTF8.GetBytes(badSigMethodDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(badSigMethodRes.IsValid);
        Assert.Equal("signature.disallowed_algorithm", badSigMethodRes.ErrorCode);

        // 8. Unknown DigestMethod URI
        var badDigestMethodDoc = (XmlDocument)baseDoc.CloneNode(true);
        ((XmlElement)badDigestMethodDoc.GetElementsByTagName("DigestMethod", SignedXml.XmlDsigNamespaceUrl)[0]!)
            .SetAttribute("Algorithm", "http://example.invalid/unknown-digest");
        var badDigestMethodRes = verifier.Verify(Encoding.UTF8.GetBytes(badDigestMethodDoc.OuterXml), material.CertificateThumbprint);
        Assert.False(badDigestMethodRes.IsValid);
        Assert.Equal("signature.disallowed_algorithm", badDigestMethodRes.ErrorCode);

        // 9. Empty byte[]
        var emptyRes = verifier.Verify([], material.CertificateThumbprint);
        Assert.False(emptyRes.IsValid);
        Assert.Equal("xml.empty", emptyRes.ErrorCode);

        // 10. Random invalid-UTF8 and random ASCII bytes
        byte[] badUtf8AndGarbage = [0xFF, 0xFE, 0x00, 0x80, 0x3C, 0x62, 0x61, 0x64];
        var badUtf8Res = verifier.Verify(badUtf8AndGarbage, material.CertificateThumbprint);
        Assert.False(badUtf8Res.IsValid);
        Assert.Equal("xml.malformed", badUtf8Res.ErrorCode);

        var randomTextRes = verifier.Verify("not xml at all !@#$%"u8.ToArray(), material.CertificateThumbprint);
        Assert.False(randomTextRes.IsValid);
        Assert.Equal("xml.malformed", randomTextRes.ErrorCode);
    }

    [Fact]
    public void Verifier_RejectsDoctypeWithIdenticalCodeAcrossCultures()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Culture DTD Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedXml = Encoding.UTF8.GetString(signer.Sign(SerializeSample(), material));
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";
        var xxePayload = $"{declaration}<!DOCTYPE PlaceholderTeifInvoice [ <!ENTITY xxe \"test\"> ]>{signedXml[declaration.Length..]}";
        var xxeBytes = Encoding.UTF8.GetBytes(xxePayload);

        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            foreach (var cultureName in new[] { "en-US", "fr-FR", "ar-TN" })
            {
                var culture = CultureInfo.GetCultureInfo(cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                var result = verifier.Verify(xxeBytes, material.CertificateThumbprint);
                Assert.False(result.IsValid);
                Assert.Equal("xml.dtd_prohibited", result.ErrorCode);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [Fact]
    public void Verifier_RejectsOversizedAndDeeplyNested_AndAcceptsSignedDocumentAtCap()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Size and Depth Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedBytes = signer.Sign(SerializeSample(), material);
        var signedXml = Encoding.UTF8.GetString(signedBytes);
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

        // 1. Cap + 1 arbitrary bytes rejected BEFORE parsing
        var oversizedBytes = new byte[PlaceholderXmlSecurity.MaxXmlBytes + 1];
        Array.Fill(oversizedBytes, (byte)'!');
        var oversizedRes = verifier.Verify(oversizedBytes, material.CertificateThumbprint);
        Assert.False(oversizedRes.IsValid);
        Assert.Equal("xml.too_large", oversizedRes.ErrorCode);

        // 2. Signed document padded with trailing whitespace AFTER document element to exact MaxXmlBytes succeeds
        var padNeeded = PlaceholderXmlSecurity.MaxXmlBytes - signedBytes.Length;
        var atCapXml = signedXml + new string(' ', padNeeded);
        var atCapBytes = Encoding.UTF8.GetBytes(atCapXml);
        Assert.Equal(PlaceholderXmlSecurity.MaxXmlBytes, atCapBytes.Length);

        var atCapRes = verifier.Verify(atCapBytes, material.CertificateThumbprint);
        Assert.True(atCapRes.IsValid);

        // 3. Depth 10,000 nesting rejected safely without StackOverflowException
        const int depth = 10_000;
        var deepXml =
            $"{declaration}<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            string.Concat(Enumerable.Repeat("<a>", depth)) +
            string.Concat(Enumerable.Repeat("</a>", depth)) +
            "</PlaceholderTeifInvoice>";
        var deepRes = verifier.Verify(Encoding.UTF8.GetBytes(deepXml), material.CertificateThumbprint);
        Assert.False(deepRes.IsValid);
        Assert.Equal("xml.depth_exceeded", deepRes.ErrorCode);
    }

    [Fact]
    public void Verifier_RejectsCommentsProcessingInstructionsAndNonWhitespaceOutsideRoot()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var verifier = new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator());
        var signer = new InterimXmlDsigInvoiceSigner(clock, verifier);
        using var cert = CreateSelfSignedCert("CN=Comments And PI Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var signedBytes = signer.Sign(SerializeSample(), material);
        Assert.True(verifier.Verify(signedBytes, material.CertificateThumbprint).IsValid);

        var signedXml = Encoding.UTF8.GetString(signedBytes);
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

        // Comments in prolog, inside root, and inside Signature all rejected with xml.comments_prohibited
        string[] commentVariants =
        [
            $"{declaration}<!-- prolog comment -->{signedXml[declaration.Length..]}",
            signedXml.Replace("<totals>", "<!-- root comment --><totals>", StringComparison.Ordinal),
            signedXml.Replace("</Signature>", "<!-- sig comment --></Signature>", StringComparison.Ordinal)
        ];

        foreach (var variant in commentVariants)
        {
            var res = verifier.Verify(Encoding.UTF8.GetBytes(variant), material.CertificateThumbprint);
            Assert.False(res.IsValid);
            Assert.Equal("xml.comments_prohibited", res.ErrorCode);
        }

        // Direct DOM defense-in-depth on ValidateRawSignatureStructure for comment inside Signature
        var domWithComment = new XmlDocument { PreserveWhitespace = true };
        domWithComment.LoadXml(signedXml);
        var domSig = (XmlElement)domWithComment.GetElementsByTagName("Signature", SignedXml.XmlDsigNamespaceUrl)[0]!;
        domSig.AppendChild(domWithComment.CreateComment("direct-dom-comment"));
        var directDomRes = InterimXmlDsigInvoiceSignatureVerifier.ValidateRawSignatureStructure(domSig);
        Assert.NotNull(directDomRes);
        Assert.False(directDomRes!.IsValid);
        Assert.Equal("signature.malformed", directDomRes.ErrorCode);

        // Processing instructions in prolog, inside root, and inside Signature all rejected with xml.comments_prohibited
        string[] piVariants =
        [
            $"{declaration}<?xml-stylesheet type=\"text/xsl\" href=\"evil.xsl\"?>{signedXml[declaration.Length..]}",
            signedXml.Replace("<totals>", "<?custom-pi body?><totals>", StringComparison.Ordinal),
            signedXml.Replace("</Signature>", "<?custom-pi sig?></Signature>", StringComparison.Ordinal)
        ];

        foreach (var variant in piVariants)
        {
            var res = verifier.Verify(Encoding.UTF8.GetBytes(variant), material.CertificateThumbprint);
            Assert.False(res.IsValid);
            Assert.Equal("xml.comments_prohibited", res.ErrorCode);
        }

        // Non-whitespace content outside the document element rejected with xml.malformed
        var epilogRes = verifier.Verify(Encoding.UTF8.GetBytes(signedXml + "unsigned-trailing-text"), material.CertificateThumbprint);
        Assert.False(epilogRes.IsValid);
        Assert.Equal("xml.malformed", epilogRes.ErrorCode);
    }

    private sealed class CountingSpyVerifier(IInvoiceSignatureVerifier inner) : IInvoiceSignatureVerifier
    {
        public int VerifyCalls { get; private set; }

        public SignatureVerificationResult Verify(byte[] signedXmlBytes, string expectedCertificateThumbprint)
        {
            VerifyCalls++;
            return inner.Verify(signedXmlBytes, expectedCertificateThumbprint);
        }

        public SignatureVerificationResult Verify(
            byte[] signedXmlBytes,
            string expectedCertificateThumbprint,
            DateTimeOffset verificationTime)
        {
            VerifyCalls++;
            return inner.Verify(signedXmlBytes, expectedCertificateThumbprint, verificationTime);
        }
    }

    [Fact]
    public void Signer_RejectsOversizedDeeplyNestedDoctypeAndComments_WithCryptographicExceptionAndNoNetwork()
    {
        var clock = new MutableSystemClock(DateTimeOffset.UtcNow);
        var spyVerifier = new CountingSpyVerifier(new InterimXmlDsigInvoiceSignatureVerifier(clock, new PlaceholderTeifSchemaValidator()));
        var signer = new InterimXmlDsigInvoiceSigner(clock, spyVerifier);
        using var cert = CreateSelfSignedCert("CN=Signer Hardening Test");
        using var material = new SigningMaterial(cert, SignerKind.Issuer);

        var unsignedBytes = SerializeSample();
        var unsignedXml = Encoding.UTF8.GetString(unsignedBytes);
        const string declaration = "<?xml version=\"1.0\" encoding=\"utf-8\"?>";

        // 1. Oversized (> MaxXmlBytes): padded valid XML past byte cap must fail BEFORE verifier/signing
        var oversizedPad = new string(' ', PlaceholderXmlSecurity.MaxXmlBytes + 1 - unsignedBytes.Length);
        var oversizedEx = Assert.Throws<CryptographicException>(() =>
            signer.Sign(Encoding.UTF8.GetBytes(unsignedXml + oversizedPad), material));
        Assert.Equal(0, spyVerifier.VerifyCalls);
        Assert.DoesNotContain("PlaceholderTeifInvoice", oversizedEx.Message, StringComparison.Ordinal);

        // 2. Depth > 64 (depth 80 valid root, safe < StackOverflow, plus depth 10,000) must reject BEFORE verifier/signing
        static byte[] BuildNestedRoot(int nestingDepth) => Encoding.UTF8.GetBytes(
            $"{declaration}<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\">" +
            string.Concat(Enumerable.Repeat("<a>", nestingDepth)) +
            string.Concat(Enumerable.Repeat("</a>", nestingDepth)) +
            "</PlaceholderTeifInvoice>");

        Assert.Throws<CryptographicException>(() => signer.Sign(BuildNestedRoot(80), material));
        Assert.Equal(0, spyVerifier.VerifyCalls);
        Assert.Throws<CryptographicException>(() => signer.Sign(BuildNestedRoot(10_000), material));
        Assert.Equal(0, spyVerifier.VerifyCalls);

        // 3. DOCTYPE / XXE pointing at local TcpListener: throws CryptographicException, zero network connections
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var xxeXml = $"{declaration}<!DOCTYPE PlaceholderTeifInvoice [ <!ENTITY xxe SYSTEM \"http://127.0.0.1:{port}/xxe.dtd\"> ]>{unsignedXml[declaration.Length..]}";
        Assert.Throws<CryptographicException>(() => signer.Sign(Encoding.UTF8.GetBytes(xxeXml), material));
        Assert.Equal(0, spyVerifier.VerifyCalls);
        Assert.False(listener.Pending());

        // 4. Comments / PIs in unsigned payload rejected with CryptographicException BEFORE verifier/signing
        var commentXml = $"{declaration}<!-- unsigned -->{unsignedXml[declaration.Length..]}";
        Assert.Throws<CryptographicException>(() => signer.Sign(Encoding.UTF8.GetBytes(commentXml), material));
        Assert.Equal(0, spyVerifier.VerifyCalls);
    }
}
