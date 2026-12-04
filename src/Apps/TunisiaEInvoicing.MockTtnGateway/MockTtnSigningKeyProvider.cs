namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.Buffers.Text;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

internal sealed record MockTtnPublicJwk(
    string Kty,
    string Use,
    string Alg,
    string Kid,
    string N,
    string E);

internal sealed record MockTtnJwksResponse(MockTtnPublicJwk[] Keys);

/// <summary>
/// Custody for the mock gateway's RS256 receipt signing key (RSA >= 3072).
/// Generates an ephemeral in-memory key in Development/Testing only when no PFX is configured;
/// fails closed outside Development/Testing unless a valid PFX path + env-var password are configured.
/// Strictly NOT a real TTN key or trust chain.
/// </summary>
internal sealed class MockTtnSigningKeyProvider : IDisposable
{
    private const int MinimumRsaKeySizeBits = 3072;

    private readonly RSA _privateRsa;
    private readonly X509Certificate2? _certificate;
    private int _disposed;

    public string KeyId { get; }
    public MockTtnPublicJwk PublicJwk { get; }

    public MockTtnSigningKeyProvider(
        IOptions<MockTtnGatewayOptions> optionsAccessor,
        IHostEnvironment environment)
        : this(optionsAccessor, environment, Environment.GetEnvironmentVariable)
    {
    }

    internal MockTtnSigningKeyProvider(
        IOptions<MockTtnGatewayOptions> optionsAccessor,
        IHostEnvironment environment,
        Func<string, string?> envResolver)
    {
        ArgumentNullException.ThrowIfNull(optionsAccessor);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(envResolver);

        var options = optionsAccessor.Value;
        var hasPfxPath = !string.IsNullOrWhiteSpace(options.Signing.PfxPath);
        var isDevOrTesting = environment.IsDevelopment() || environment.IsEnvironment("Testing");

        if (hasPfxPath)
        {
            var passwordEnvVar = options.Signing.PfxPasswordEnvironmentVariable;
            if (string.IsNullOrWhiteSpace(passwordEnvVar))
            {
                throw new InvalidOperationException(
                    "MockTtn:Signing:PfxPasswordEnvironmentVariable is required when PfxPath is configured.");
            }

            var password = envResolver(passwordEnvVar.Trim());
            if (password is null)
            {
                throw new InvalidOperationException(
                    $"Mock gateway signing PFX password environment variable '{passwordEnvVar}' is not set.");
            }

            if (!File.Exists(options.Signing.PfxPath))
            {
                throw new InvalidOperationException("Configured MockTtn signing PFX file does not exist.");
            }

            var flags = OperatingSystem.IsMacOS()
                ? X509KeyStorageFlags.DefaultKeySet
                : X509KeyStorageFlags.EphemeralKeySet;

            var cert = X509CertificateLoader.LoadPkcs12FromFile(options.Signing.PfxPath, password.AsSpan(), flags);
            var rsa = cert.GetRSAPrivateKey();
            if (rsa is null || rsa.KeySize < MinimumRsaKeySizeBits)
            {
                rsa?.Dispose();
                cert.Dispose();
                throw new InvalidOperationException(
                    $"MockTtn gateway signing certificate must contain an RSA private key of at least {MinimumRsaKeySizeBits} bits.");
            }

            _certificate = cert;
            _privateRsa = rsa;
        }
        else
        {
            if (!isDevOrTesting)
            {
                throw new InvalidOperationException(
                    $"MockTtn:Signing:PfxPath is required in environment '{environment.EnvironmentName}'. Refusing to generate an ephemeral mock key.");
            }

            _privateRsa = RSA.Create(MinimumRsaKeySizeBits);
        }

        var spkiHash = SHA256.HashData(_privateRsa.ExportSubjectPublicKeyInfo());
        KeyId = "mock-ttn-" + Convert.ToHexStringLower(spkiHash)[..16];

        var pubParams = _privateRsa.ExportParameters(includePrivateParameters: false);
        PublicJwk = new MockTtnPublicJwk(
            Kty: "RSA",
            Use: "sig",
            Alg: "RS256",
            Kid: KeyId,
            N: Base64Url.EncodeToString(pubParams.Modulus!),
            E: Base64Url.EncodeToString(pubParams.Exponent!));
    }

    public byte[] SignSha256Pkcs1(ReadOnlySpan<byte> signingInput)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _privateRsa.SignData(signingInput, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    public void Dispose()
    {
        if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _privateRsa.Dispose();
            _certificate?.Dispose();
        }
    }
}
