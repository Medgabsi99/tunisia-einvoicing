namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// In-memory self-signed RSA 3072 development signing key provider.
/// Registered ONLY in Development or Testing environments (NOT a security boundary).
/// Cached per tenant for the process lifetime and never written to disk.
/// </summary>
internal sealed class DevelopmentSelfSignedKeyProvider : ISigningKeyProvider
{
    private const int DevRsaKeySizeBits = 3072;

    private static readonly Action<ILogger, Guid, string, Exception?> LogDevKeyCreated =
        LoggerMessage.Define<Guid, string>(
            LogLevel.Warning,
            new EventId(6101, "DevelopmentSigningKeyGenerated"),
            "Generated ephemeral in-memory self-signed RSA 3072 development certificate for tenant {TenantId} (thumbprint {Thumbprint}). Development/Testing is NOT a security boundary; do not use in production.");

    private readonly ISystemClock _clock;
    private readonly ILogger<DevelopmentSelfSignedKeyProvider> _logger;
    private readonly ConcurrentDictionary<Guid, Lazy<byte[]>> _tenantPkcs12Cache = new();

    public DevelopmentSelfSignedKeyProvider(
        ISystemClock clock,
        ILogger<DevelopmentSelfSignedKeyProvider> logger)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public SigningMaterial GetSigningKey(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new SigningKeyUnavailableException("Tenant identifier cannot be empty.");
        }

        var lazyPfx = _tenantPkcs12Cache.GetOrAdd(
            tenantId,
            id => new Lazy<byte[]>(() => GenerateInMemoryPkcs12(id), LazyThreadSafetyMode.ExecutionAndPublication));

        var pfxBytes = lazyPfx.Value;
        var flags = OperatingSystem.IsMacOS()
            ? X509KeyStorageFlags.DefaultKeySet
            : X509KeyStorageFlags.EphemeralKeySet;

        // Load a fresh per-call disposable handle from the cached in-memory PKCS#12 bytes
        // so callers disposing SigningMaterial never corrupt the process-lifetime cache.
        var cert = X509CertificateLoader.LoadPkcs12(pfxBytes, ReadOnlySpan<char>.Empty, flags);
        return new SigningMaterial(cert, SignerKind.Issuer);
    }

    private byte[] GenerateInMemoryPkcs12(Guid tenantId)
    {
        using var rsa = RSA.Create(DevRsaKeySizeBits);
        var subject = $"CN=DEV ONLY - not for production - {tenantId:D}";
        var request = new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        request.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(certificateAuthority: false, hasPathLengthConstraint: false, pathLengthConstraint: 0, critical: true));
        request.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));

        var utcNow = _clock.UtcNow;
        using var created = request.CreateSelfSigned(utcNow.AddMinutes(-5), utcNow.AddDays(30));

        var thumbprint = created.GetCertHashString(HashAlgorithmName.SHA256).ToUpperInvariant();
        LogDevKeyCreated(_logger, tenantId, thumbprint, null);

        return created.Export(X509ContentType.Pkcs12);
    }
}
