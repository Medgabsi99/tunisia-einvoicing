namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Modules.Submission.Contracts;

/// <summary>
/// Strictly verifies compact JWS-like MOCK receipts (<c>header.payload.signature</c>)
/// produced by the Mock TTN Gateway (<c>v == "mock-ttn-receipt-v0"</c>).
/// Enforces pinned gateway RSA (&gt;= 3072-bit) public keys, explicit <c>RS256</c> algorithm pinning,
/// fixed-time <c>documentSha256</c> comparison, and <c>[signed_at - 5 min, now + 5 min]</c> time bounds.
/// Never throws on untrusted receipts; always returns typed failure codes.
/// </summary>
internal sealed partial class MockTtnReceiptVerifier : IMockTtnReceiptVerifier
{
    internal const string GatewayHttpClientName = "MockTtnGateway";
    private const int MaxCompactReceiptBytes = 8192;
    private const int MaxHeaderBytes = 2048;
    private const int MaxPayloadBytes = 4096;
    private const int MinimumRsaKeyBits = 3072;
    private static readonly TimeSpan TimeSkewTolerance = TimeSpan.FromMinutes(5);

    private static readonly HashSet<string> AllowedHeaderNames = new(StringComparer.Ordinal)
    {
        "alg",
        "typ",
        "kid"
    };

    private readonly IOptions<SubmissionGatewayOptions> _gatewayOptions;
    private readonly IHostEnvironment _environment;
    private readonly TimeProvider _timeProvider;
    private readonly IHttpClientFactory? _httpClientFactory;

    public MockTtnReceiptVerifier(
        IOptions<SubmissionGatewayOptions> gatewayOptions,
        IHostEnvironment environment,
        TimeProvider timeProvider,
        IHttpClientFactory? httpClientFactory = null)
    {
        _gatewayOptions = gatewayOptions ?? throw new ArgumentNullException(nameof(gatewayOptions));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _httpClientFactory = httpClientFactory;
    }

    [GeneratedRegex("^MOCK-[0-9A-Fa-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex RegistrationReferenceRegex();

    [GeneratedRegex("^[0-9A-Fa-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Hex64Regex();

    public async Task<ReceiptVerificationResult> VerifyAsync(
        string compactReceipt,
        string expectedDocumentSha256,
        DateTimeOffset signedAt,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(compactReceipt) ||
            string.IsNullOrWhiteSpace(expectedDocumentSha256) ||
            !Hex64Regex().IsMatch(expectedDocumentSha256))
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        if (Encoding.UTF8.GetByteCount(compactReceipt) > MaxCompactReceiptBytes)
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        // Reject any whitespace or non-ASCII characters in compact serialization.
        for (var i = 0; i < compactReceipt.Length; i++)
        {
            var ch = compactReceipt[i];
            if (ch <= 0x20 || ch > 0x7E)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }
        }

        var parts = compactReceipt.Split('.');
        if (parts.Length != 3 ||
            string.IsNullOrEmpty(parts[0]) ||
            string.IsNullOrEmpty(parts[1]) ||
            string.IsNullOrEmpty(parts[2]))
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        if (!TryDecodeStrictBase64Url(parts[0], out var headerBytes) ||
            !TryDecodeStrictBase64Url(parts[1], out var payloadBytes) ||
            !TryDecodeStrictBase64Url(parts[2], out var signatureBytes))
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        if (headerBytes.Length == 0 ||
            headerBytes.Length > MaxHeaderBytes ||
            payloadBytes.Length == 0 ||
            payloadBytes.Length > MaxPayloadBytes ||
            signatureBytes.Length == 0 ||
            signatureBytes.Length > 1024)
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        // 1. Parse and validate JWS header strictly (alg == RS256, typ/kid present, no crit/embedded keys).
        string headerKid;
        try
        {
            using var headerDoc = JsonDocument.Parse(headerBytes);
            if (headerDoc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            if (!headerDoc.RootElement.TryGetProperty("alg", out var algProp) ||
                algProp.ValueKind != JsonValueKind.String)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            var alg = algProp.GetString();
            if (!string.Equals(alg, "RS256", StringComparison.Ordinal))
            {
                return ReceiptVerificationResult.Invalid("receipt.alg_not_allowed");
            }

            foreach (var prop in headerDoc.RootElement.EnumerateObject())
            {
                if (!AllowedHeaderNames.Contains(prop.Name))
                {
                    // Reject crit, jwk, jku, x5c, x5u, and any unknown critical/header extensions.
                    return ReceiptVerificationResult.Invalid("receipt.malformed");
                }
            }

            if (!headerDoc.RootElement.TryGetProperty("typ", out var typProp) ||
                typProp.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(typProp.GetString()))
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            if (!headerDoc.RootElement.TryGetProperty("kid", out var kidProp) ||
                kidProp.ValueKind != JsonValueKind.String)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            headerKid = kidProp.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(headerKid) || headerKid.Length > 128)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }
        }
        catch (JsonException)
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }

        // 2. Resolve pinned gateway RSA public key for headerKid.
        using var publicRsa = await ResolvePinnedRsaPublicKeyAsync(headerKid, cancellationToken);
        if (publicRsa is null || publicRsa.KeySize < MinimumRsaKeyBits)
        {
            return ReceiptVerificationResult.Invalid("receipt.key_unknown");
        }

        // 3. Verify RS256 signature BEFORE trusting any payload claims.
        var signingInput = Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}");
        bool signatureValid;
        try
        {
            signatureValid = publicRsa.VerifyData(
                signingInput,
                signatureBytes,
                HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return ReceiptVerificationResult.Invalid("receipt.signature_invalid");
        }

        if (!signatureValid)
        {
            return ReceiptVerificationResult.Invalid("receipt.signature_invalid");
        }

        // 4. Parse and validate receipt payload claims.
        try
        {
            using var payloadDoc = JsonDocument.Parse(payloadBytes);
            var root = payloadDoc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            if (!TryGetRequiredString(root, "v", out var version) ||
                !string.Equals(version, "mock-ttn-receipt-v0", StringComparison.Ordinal))
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            if (!TryGetRequiredString(root, "gatewayKeyId", out var payloadKeyId))
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            if (!string.Equals(payloadKeyId, headerKid, StringComparison.Ordinal))
            {
                return ReceiptVerificationResult.Invalid("receipt.key_unknown");
            }

            if (!TryGetRequiredString(root, "registrationReference", out var registrationReference) ||
                !RegistrationReferenceRegex().IsMatch(registrationReference))
            {
                return ReceiptVerificationResult.Invalid("receipt.reference_invalid");
            }

            if (!TryGetRequiredString(root, "documentSha256", out var receiptShaHex) ||
                !Hex64Regex().IsMatch(receiptShaHex))
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            var expectedDigest = Convert.FromHexString(expectedDocumentSha256);
            var actualDigest = Convert.FromHexString(receiptShaHex);
            if (!CryptographicOperations.FixedTimeEquals(expectedDigest, actualDigest))
            {
                return ReceiptVerificationResult.Invalid("receipt.hash_mismatch");
            }

            if (!TryGetRequiredString(root, "registeredAt", out var registeredAtRaw) ||
                !DateTimeOffset.TryParse(
                    registeredAtRaw,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var registeredAt) ||
                registeredAt.Offset != TimeSpan.Zero)
            {
                return ReceiptVerificationResult.Invalid("receipt.malformed");
            }

            var now = _timeProvider.GetUtcNow();
            var minAllowed = signedAt.Subtract(TimeSkewTolerance);
            var maxAllowed = now.Add(TimeSkewTolerance);
            if (registeredAt < minAllowed || registeredAt > maxAllowed)
            {
                return ReceiptVerificationResult.Invalid("receipt.time_out_of_range");
            }

            return ReceiptVerificationResult.Valid(
                registrationReference,
                receiptShaHex.ToLowerInvariant(),
                registeredAt,
                payloadKeyId);
        }
        catch (JsonException)
        {
            return ReceiptVerificationResult.Invalid("receipt.malformed");
        }
    }

    private async Task<RSA?> ResolvePinnedRsaPublicKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        var receiptOptions = _gatewayOptions.Value.Receipt;

        if (receiptOptions.PinnedPublicKeyPems.TryGetValue(keyId, out var inlinePem) &&
            !string.IsNullOrWhiteSpace(inlinePem))
        {
            return TryImportPemPublicKey(inlinePem);
        }

        if (!string.IsNullOrWhiteSpace(receiptOptions.PublicKeyPath) && File.Exists(receiptOptions.PublicKeyPath))
        {
            var fromFile = await TryLoadKeyFromFileAsync(receiptOptions.PublicKeyPath, receiptOptions.KeyId, keyId, cancellationToken);
            if (fromFile is not null)
            {
                return fromFile;
            }
        }

        // Development-only convenience lookup (/mock-ttn/v0/keys), strictly off by default and prohibited outside Development.
        if (_environment.IsDevelopment() &&
            receiptOptions.FetchKeysFromGatewayInDevelopment &&
            _httpClientFactory is not null)
        {
            return await TryFetchDevelopmentKeyAsync(keyId, cancellationToken);
        }

        return null;
    }

    private async Task<RSA?> TryFetchDevelopmentKeyAsync(string keyId, CancellationToken cancellationToken)
    {
        try
        {
            var client = _httpClientFactory!.CreateClient(GatewayHttpClientName);
            using var response = await client.GetAsync("/mock-ttn/v0/keys", cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var rawJson = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(rawJson) || rawJson.Length > 32_768)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(rawJson);
            return ExtractMatchingRsaFromJwkDocument(doc.RootElement, keyId);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private static async Task<RSA?> TryLoadKeyFromFileAsync(
        string filePath,
        string? configuredKeyId,
        string requestedKeyId,
        CancellationToken cancellationToken)
    {
        try
        {
            var content = await File.ReadAllTextAsync(filePath, cancellationToken);
            var trimmed = content.TrimStart();
            if (trimmed.StartsWith("-----BEGIN", StringComparison.Ordinal))
            {
                if (string.IsNullOrWhiteSpace(configuredKeyId) ||
                    !string.Equals(configuredKeyId.Trim(), requestedKeyId, StringComparison.Ordinal))
                {
                    return null;
                }

                return TryImportPemPublicKey(content);
            }

            using var doc = JsonDocument.Parse(content);
            return ExtractMatchingRsaFromJwkDocument(doc.RootElement, requestedKeyId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private static RSA? ExtractMatchingRsaFromJwkDocument(JsonElement root, string requestedKeyId)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("keys", out var keysProp) && keysProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in keysProp.EnumerateArray())
            {
                var candidate = TryImportSingleJwk(item, requestedKeyId);
                if (candidate is not null)
                {
                    return candidate;
                }
            }

            return null;
        }

        return root.ValueKind == JsonValueKind.Object ? TryImportSingleJwk(root, requestedKeyId) : null;
    }

    private static RSA? TryImportSingleJwk(JsonElement jwk, string requestedKeyId)
    {
        if (!TryGetRequiredString(jwk, "kty", out var kty) || !string.Equals(kty, "RSA", StringComparison.Ordinal))
        {
            return null;
        }

        if (jwk.TryGetProperty("alg", out var algProp) &&
            algProp.ValueKind == JsonValueKind.String &&
            !string.Equals(algProp.GetString(), "RS256", StringComparison.Ordinal))
        {
            return null;
        }

        if (!TryGetRequiredString(jwk, "kid", out var kid) ||
            !string.Equals(kid, requestedKeyId, StringComparison.Ordinal))
        {
            return null;
        }

        if (!TryGetRequiredString(jwk, "n", out var nStr) ||
            !TryGetRequiredString(jwk, "e", out var eStr) ||
            !TryDecodeStrictBase64Url(nStr, out var nBytes) ||
            !TryDecodeStrictBase64Url(eStr, out var eBytes))
        {
            return null;
        }

        var rsa = RSA.Create();
        try
        {
            rsa.ImportParameters(new RSAParameters { Modulus = nBytes, Exponent = eBytes });
            if (rsa.KeySize < MinimumRsaKeyBits)
            {
                rsa.Dispose();
                return null;
            }

            return rsa;
        }
        catch (CryptographicException)
        {
            rsa.Dispose();
            return null;
        }
    }

    private static RSA? TryImportPemPublicKey(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize < MinimumRsaKeyBits)
            {
                rsa.Dispose();
                return null;
            }

            return rsa;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            rsa.Dispose();
            return null;
        }
    }

    private static bool TryGetRequiredString(JsonElement obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var s = prop.GetString();
        if (string.IsNullOrEmpty(s))
        {
            return false;
        }

        value = s;
        return true;
    }

    private static bool TryDecodeStrictBase64Url(string input, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(input))
        {
            return false;
        }

        // Strict RFC 4648 base64url without '=' padding.
        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            var isValidChar =
                (c >= 'A' && c <= 'Z') ||
                (c >= 'a' && c <= 'z') ||
                (c >= '0' && c <= '9') ||
                c == '-' ||
                c == '_';
            if (!isValidChar)
            {
                return false;
            }
        }

        if (input.Length % 4 == 1)
        {
            return false;
        }

        return TryAllocDecodeBase64Url(input, out bytes);
    }

    private static bool TryAllocDecodeBase64Url(string input, out byte[] bytes)
    {
        try
        {
            bytes = Base64Url.DecodeFromChars(input.AsSpan());
            return true;
        }
        catch (FormatException)
        {
            bytes = [];
            return false;
        }
    }
}
