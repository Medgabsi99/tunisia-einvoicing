namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal sealed record MockTtnInvoiceRegisteredResponse(
    string RegistrationReference,
    string DocumentSha256,
    string RegisteredAt,
    string Receipt);

internal sealed record MockTtnErrorResponse(string Code);

/// <summary>
/// Issues canonical compact JWS-like MOCK receipts signed with the mock gateway RSA key (RS256).
/// Explicitly labelled NOT a real TTN countersignature.
/// </summary>
internal sealed class MockTtnReceiptFactory
{
    private readonly MockTtnSigningKeyProvider _keyProvider;
    private readonly TimeProvider _timeProvider;

    public MockTtnReceiptFactory(
        MockTtnSigningKeyProvider keyProvider,
        TimeProvider timeProvider)
    {
        _keyProvider = keyProvider ?? throw new ArgumentNullException(nameof(keyProvider));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    public MockTtnInvoiceRegisteredResponse CreateRegisteredResponse(string documentSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentSha256);

        var registrationReference = "MOCK-" + RandomNumberGenerator.GetHexString(16, lowercase: false);
        var registeredAtUtc = _timeProvider.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        var headerJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            alg = "RS256",
            typ = "mock-ttn-receipt+jwt",
            kid = _keyProvider.KeyId
        });

        var payloadJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            v = MockTtnProtocolConstants.ReceiptVersion,
            registrationReference,
            documentSha256,
            registeredAt = registeredAtUtc,
            gatewayKeyId = _keyProvider.KeyId
        });

        var headerB64 = Base64Url.EncodeToString(headerJson);
        var payloadB64 = Base64Url.EncodeToString(payloadJson);
        var signingInput = $"{headerB64}.{payloadB64}";
        var signature = _keyProvider.SignSha256Pkcs1(Encoding.ASCII.GetBytes(signingInput));
        var signatureB64 = Base64Url.EncodeToString(signature);

        var compactReceipt = $"{signingInput}.{signatureB64}";

        return new MockTtnInvoiceRegisteredResponse(
            RegistrationReference: registrationReference,
            DocumentSha256: documentSha256,
            RegisteredAt: registeredAtUtc,
            Receipt: compactReceipt);
    }
}
