namespace TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

using System;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Serialization;
using System.Threading;

/// <summary>
/// Identifies whether the electronic signature is produced by the issuer legal entity itself
/// or by an authorised person per Décret gouvernemental n° 2016-1066 art. 3 (A53).
/// </summary>
public enum SignerKind
{
    Issuer = 1,
    AuthorisedPerson = 2
}

/// <summary>
/// Disposable holder for tenant signing material (private-key-bearing X.509 certificate + signer kind).
/// Its <see cref="ToString"/> and JSON representations never expose private or raw certificate bytes.
/// </summary>
public sealed class SigningMaterial : IDisposable
{
    private int _disposed;

    public SigningMaterial(
        X509Certificate2 certificate,
        SignerKind signerKind)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (!certificate.HasPrivateKey)
        {
            throw new ArgumentException("Signing certificate must contain an accessible private key.", nameof(certificate));
        }

        if (!Enum.IsDefined(signerKind))
        {
            throw new ArgumentOutOfRangeException(nameof(signerKind), "Unsupported signer kind.");
        }

        Certificate = certificate;
        SignerKind = signerKind;
        CertificateThumbprint = certificate.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
    }

    /// <summary>
    /// Signing certificate carrying the private key handle. Excluded from JSON serialization.
    /// </summary>
    [JsonIgnore]
    public X509Certificate2 Certificate { get; }

    public SignerKind SignerKind { get; }

    /// <summary>
    /// Uppercase hexadecimal SHA-256 certificate thumbprint (64 characters).
    /// </summary>
    public string CertificateThumbprint { get; }

    public override string ToString()
        => $"SigningMaterial(SignerKind={SignerKind}, CertificateThumbprint={CertificateThumbprint})";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            Certificate.Dispose();
        }
    }
}

/// <summary>
/// Result of verifying an interim enveloped XMLDSig signature.
/// </summary>
public sealed record SignatureVerificationResult(
    bool IsValid,
    string? ErrorCode,
    string? Message,
    string? SignerThumbprint = null)
{
    public static SignatureVerificationResult Valid(string signerThumbprint)
        => new(true, null, null, signerThumbprint);

    public static SignatureVerificationResult Invalid(string errorCode, string message)
        => new(false, errorCode, message, null);
}

/// <summary>
/// Thrown when no valid signing key material is available for the tenant (stable code: signing.key_unavailable).
/// </summary>
public sealed class SigningKeyUnavailableException : Exception
{
    public const string ErrorCode = "signing.key_unavailable";

    public string Code { get; } = ErrorCode;

    public SigningKeyUnavailableException()
        : base("Signing key material is not available for the tenant.")
    {
    }

    public SigningKeyUnavailableException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Produces an INTERIM enveloped XMLDSig signature (RSA-SHA256, exclusive C14N).
/// Explicitly NOT XAdES, NOT a qualified signature, and NOT accepted by TTN (OPEN question 3).
/// </summary>
public interface IInvoiceSigner
{
    byte[] Sign(byte[] unsignedXmlBytes, SigningMaterial material);
}

/// <summary>
/// Verifies an INTERIM enveloped XMLDSig signature against an expected SHA-256 certificate thumbprint.
/// Performs strict structural/anti-wrapping checks and zero network calls (no OCSP/CRL/AIA).
/// </summary>
public interface IInvoiceSignatureVerifier
{
    SignatureVerificationResult Verify(byte[] signedXmlBytes, string expectedCertificateThumbprint);

    SignatureVerificationResult Verify(
        byte[] signedXmlBytes,
        string expectedCertificateThumbprint,
        DateTimeOffset verificationTime);
}

/// <summary>
/// Supplies per-tenant <see cref="SigningMaterial"/> or throws <see cref="SigningKeyUnavailableException"/>.
/// </summary>
public interface ISigningKeyProvider
{
    SigningMaterial GetSigningKey(Guid tenantId);
}
