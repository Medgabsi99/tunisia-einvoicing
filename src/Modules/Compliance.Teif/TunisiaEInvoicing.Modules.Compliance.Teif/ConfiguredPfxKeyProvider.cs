namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// Loads per-tenant PKCS#12 (.pfx) signing certificates from configuration references without storing
/// or caching password literals. Fails closed with <see cref="SigningKeyUnavailableException"/>.
/// </summary>
internal sealed class ConfiguredPfxKeyProvider : ISigningKeyProvider
{
    private const int MinimumRsaKeySizeBits = 2048;

    private readonly IConfiguration _configuration;
    private readonly ISystemClock _clock;
    private readonly Func<string, string?> _environmentVariableResolver;

    public ConfiguredPfxKeyProvider(
        IConfiguration configuration,
        ISystemClock clock)
        : this(configuration, clock, Environment.GetEnvironmentVariable)
    {
    }

    internal ConfiguredPfxKeyProvider(
        IConfiguration configuration,
        ISystemClock clock,
        Func<string, string?> environmentVariableResolver)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _environmentVariableResolver = environmentVariableResolver ?? throw new ArgumentNullException(nameof(environmentVariableResolver));
    }

    public SigningMaterial GetSigningKey(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
        {
            throw new SigningKeyUnavailableException();
        }

        var section = _configuration.GetSection($"Signing:Keys:{tenantId:D}");
        var pfxPath = section["PfxPath"];
        var passwordEnvVar = section["PfxPasswordEnvironmentVariable"];
        var signerKindRaw = section["SignerKind"];

        if (string.IsNullOrWhiteSpace(pfxPath) || string.IsNullOrWhiteSpace(passwordEnvVar))
        {
            throw new SigningKeyUnavailableException();
        }

        var signerKind = ParseSignerKind(signerKindRaw);

        // Read decrypted password on demand per call and never cache it on the instance.
        var password = _environmentVariableResolver(passwordEnvVar.Trim());
        if (password is null)
        {
            throw new SigningKeyUnavailableException();
        }

        if (!File.Exists(pfxPath))
        {
            throw new SigningKeyUnavailableException();
        }

        X509Certificate2? cert = null;
        try
        {
            var flags = OperatingSystem.IsMacOS()
                ? X509KeyStorageFlags.DefaultKeySet
                : X509KeyStorageFlags.EphemeralKeySet;

            cert = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password.AsSpan(), flags);
            ValidateCertificate(cert, _clock.UtcNow.UtcDateTime);
            return new SigningMaterial(cert, signerKind);
        }
        catch (SigningKeyUnavailableException)
        {
            cert?.Dispose();
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            cert?.Dispose();
            throw new SigningKeyUnavailableException("Signing key material could not be loaded.");
        }
    }

    private static SignerKind ParseSignerKind(string? signerKindRaw)
    {
        if (string.IsNullOrWhiteSpace(signerKindRaw))
        {
            return SignerKind.Issuer;
        }

        if (!Enum.TryParse<SignerKind>(signerKindRaw.Trim(), ignoreCase: true, out var kind) ||
            !Enum.IsDefined(kind))
        {
            throw new SigningKeyUnavailableException();
        }

        return kind;
    }

    private static void ValidateCertificate(X509Certificate2 cert, DateTime utcNow)
    {
        if (!cert.HasPrivateKey)
        {
            throw new SigningKeyUnavailableException();
        }

        using var rsaPublic = cert.GetRSAPublicKey();
        if (rsaPublic is null || rsaPublic.KeySize < MinimumRsaKeySizeBits)
        {
            throw new SigningKeyUnavailableException();
        }

        var notBeforeUtc = cert.NotBefore.ToUniversalTime();
        var notAfterUtc = cert.NotAfter.ToUniversalTime();
        if (utcNow < notBeforeUtc || utcNow > notAfterUtc)
        {
            throw new SigningKeyUnavailableException();
        }

        var keyUsage = cert.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        if (keyUsage is not null && !keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature))
        {
            throw new SigningKeyUnavailableException();
        }
    }
}
