namespace TunisiaEInvoicing.MockTtnGateway;

/// <summary>
/// Mock TTN gateway configuration and protocol constants.
/// Explicitly NOT the real El Fatoora / Tunisie Tradenet protocol or trust chain.
/// </summary>
internal static class MockTtnProtocolConstants
{
    public const int MaxXmlBytes = 2_097_152;
    public const int MaxXmlElementDepth = 64;
    public const string PlaceholderNamespace = "urn:example:einvoicing:placeholder:v0";
    public const string RootElementName = "PlaceholderTeifInvoice";
    public const string ProfileHeaderName = "X-Mock-Ttn-Profile";
    public const string ProfileHeaderValue = "mock-v0";
    public const string NoticeHeaderName = "X-Mock-Ttn-Notice";
    public const string NoticeHeaderValue = "MOCK receipt, not a TTN countersignature";
    public const string ApiKeyHeaderName = "X-Mock-Ttn-Api-Key";
    public const string IdempotencyKeyHeaderName = "Idempotency-Key";
    public const string IdempotentReplayedHeaderName = "Idempotent-Replayed";
    public const string ReceiptVersion = "mock-ttn-receipt-v0";
    public const int MaxStoredEntries = 4096;
    public const int Transient503AttemptCount = 2;
}

internal sealed class MockTtnGatewayOptions
{
    public const string SectionName = "MockTtn";

    public MockTtnAuthOptions Auth { get; set; } = new();
    public MockTtnSigningOptions Signing { get; set; } = new();
    public MockTtnDelayOptions Delay { get; set; } = new();
}

internal sealed class MockTtnAuthOptions
{
    public string ApiKeyEnvironmentVariable { get; set; } = string.Empty;
}

internal sealed class MockTtnSigningOptions
{
    public string PfxPath { get; set; } = string.Empty;
    public string PfxPasswordEnvironmentVariable { get; set; } = string.Empty;
}

internal sealed class MockTtnDelayOptions
{
    public int AmbiguousTimeoutMilliseconds { get; set; } = 15_000;
}
