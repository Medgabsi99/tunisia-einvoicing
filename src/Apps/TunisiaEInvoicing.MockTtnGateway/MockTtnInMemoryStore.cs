namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

internal sealed record MockTtnDispatchResult(
    int StatusCode,
    MockTtnInvoiceRegisteredResponse? RegisteredResponse,
    MockTtnErrorResponse? ErrorResponse,
    bool IsReplayed,
    bool DelayBeforeResponding,
    int? RetryAfterSeconds);

/// <summary>
/// Thread-safe bounded in-memory idempotency and scenario-counter store for the Mock TTN gateway.
/// Explicitly mock-only (process-local, bounded FIFO eviction at 4096 entries).
/// </summary>
internal sealed class MockTtnInMemoryStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _insertionOrder = new();
    private readonly Dictionary<string, List<string>> _issuedRegistrationsByDocumentSha256 = new(StringComparer.Ordinal);
    private readonly Queue<string> _documentOrder = new();
    private readonly MockTtnReceiptFactory _receiptFactory;

    public MockTtnInMemoryStore(MockTtnReceiptFactory receiptFactory)
    {
        _receiptFactory = receiptFactory ?? throw new ArgumentNullException(nameof(receiptFactory));
    }

    public MockTtnDispatchResult Process(string normalizedIdempotencyKey, ParsedMockInvoiceXml parsed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedIdempotencyKey);
        ArgumentNullException.ThrowIfNull(parsed);

        lock (_gate)
        {
            if (_entries.TryGetValue(normalizedIdempotencyKey, out var existing))
            {
                if (!FixedTimeEqualsAscii(existing.BodySha256, parsed.DocumentSha256))
                {
                    return new MockTtnDispatchResult(
                        StatusCode: 422,
                        RegisteredResponse: null,
                        ErrorResponse: new MockTtnErrorResponse("mock_ttn.idempotency_key_reuse"),
                        IsReplayed: false,
                        DelayBeforeResponding: false,
                        RetryAfterSeconds: null);
                }

                if (existing.StoredOutcome is not null)
                {
                    existing.ReplayCount++;
                    return new MockTtnDispatchResult(
                        StatusCode: existing.StoredOutcome.StatusCode,
                        RegisteredResponse: existing.StoredOutcome.RegisteredResponse,
                        ErrorResponse: existing.StoredOutcome.ErrorResponse,
                        IsReplayed: true,
                        DelayBeforeResponding: false,
                        RetryAfterSeconds: null);
                }
            }
            else
            {
                EvictIfFull();
                existing = new Entry(parsed.DocumentSha256);
                _entries[normalizedIdempotencyKey] = existing;
                _insertionOrder.Enqueue(normalizedIdempotencyKey);
            }

            if (parsed.InvoiceNumber.EndsWith("9999", StringComparison.Ordinal))
            {
                var err = new MockTtnErrorResponse("mock_ttn.rejected_invalid_supplier");
                existing.StoredOutcome = new StoredOutcome(422, null, err);
                return new MockTtnDispatchResult(
                    StatusCode: 422,
                    RegisteredResponse: null,
                    ErrorResponse: err,
                    IsReplayed: false,
                    DelayBeforeResponding: false,
                    RetryAfterSeconds: null);
            }

            if (parsed.InvoiceNumber.EndsWith("9998", StringComparison.Ordinal))
            {
                existing.TransientAttemptCount++;
                if (existing.TransientAttemptCount <= MockTtnProtocolConstants.Transient503AttemptCount)
                {
                    return new MockTtnDispatchResult(
                        StatusCode: 503,
                        RegisteredResponse: null,
                        ErrorResponse: new MockTtnErrorResponse("mock_ttn.temporarily_unavailable"),
                        IsReplayed: false,
                        DelayBeforeResponding: false,
                        RetryAfterSeconds: null);
                }

                var registeredAfterRetry = _receiptFactory.CreateRegisteredResponse(parsed.DocumentSha256);
                RecordIssuedRegistration(parsed.DocumentSha256, registeredAfterRetry.RegistrationReference);
                existing.StoredOutcome = new StoredOutcome(200, registeredAfterRetry, null);
                return new MockTtnDispatchResult(
                    StatusCode: 200,
                    RegisteredResponse: registeredAfterRetry,
                    ErrorResponse: null,
                    IsReplayed: false,
                    DelayBeforeResponding: false,
                    RetryAfterSeconds: null);
            }

            if (parsed.InvoiceNumber.EndsWith("9997", StringComparison.Ordinal))
            {
                // Persist result BEFORE delaying so retry with the same key deterministically replays Registered.
                var registeredBeforeTimeout = _receiptFactory.CreateRegisteredResponse(parsed.DocumentSha256);
                RecordIssuedRegistration(parsed.DocumentSha256, registeredBeforeTimeout.RegistrationReference);
                existing.StoredOutcome = new StoredOutcome(200, registeredBeforeTimeout, null);
                return new MockTtnDispatchResult(
                    StatusCode: 200,
                    RegisteredResponse: registeredBeforeTimeout,
                    ErrorResponse: null,
                    IsReplayed: false,
                    DelayBeforeResponding: true,
                    RetryAfterSeconds: null);
            }

            if (parsed.InvoiceNumber.EndsWith("9996", StringComparison.Ordinal))
            {
                return new MockTtnDispatchResult(
                    StatusCode: 429,
                    RegisteredResponse: null,
                    ErrorResponse: new MockTtnErrorResponse("mock_ttn.rate_limited"),
                    IsReplayed: false,
                    DelayBeforeResponding: false,
                    RetryAfterSeconds: 1);
            }

            var registered = _receiptFactory.CreateRegisteredResponse(parsed.DocumentSha256);
            RecordIssuedRegistration(parsed.DocumentSha256, registered.RegistrationReference);
            existing.StoredOutcome = new StoredOutcome(200, registered, null);
            return new MockTtnDispatchResult(
                StatusCode: 200,
                RegisteredResponse: registered,
                ErrorResponse: null,
                IsReplayed: false,
                DelayBeforeResponding: false,
                RetryAfterSeconds: null);
        }
    }

    public IReadOnlyList<string> GetIssuedRegistrationsForDocument(string documentSha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(documentSha256);

        lock (_gate)
        {
            return _issuedRegistrationsByDocumentSha256.TryGetValue(documentSha256, out var list)
                ? [.. list]
                : [];
        }
    }

    public int GetReplayCount(string normalizedIdempotencyKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedIdempotencyKey);

        lock (_gate)
        {
            return _entries.TryGetValue(normalizedIdempotencyKey, out var entry)
                ? entry.ReplayCount
                : 0;
        }
    }

    private void RecordIssuedRegistration(string documentSha256, string registrationReference)
    {
        if (!_issuedRegistrationsByDocumentSha256.TryGetValue(documentSha256, out var list))
        {
            while (_issuedRegistrationsByDocumentSha256.Count >= MockTtnProtocolConstants.MaxStoredEntries && _documentOrder.Count > 0)
            {
                var oldestDoc = _documentOrder.Dequeue();
                _issuedRegistrationsByDocumentSha256.Remove(oldestDoc);
            }

            list = [];
            _issuedRegistrationsByDocumentSha256[documentSha256] = list;
            _documentOrder.Enqueue(documentSha256);
        }

        list.Add(registrationReference);
    }

    private void EvictIfFull()
    {
        while (_entries.Count >= MockTtnProtocolConstants.MaxStoredEntries && _insertionOrder.Count > 0)
        {
            var oldestKey = _insertionOrder.Dequeue();
            _entries.Remove(oldestKey);
        }
    }

    private static bool FixedTimeEqualsAscii(string a, string b)
    {
        var bytesA = Encoding.ASCII.GetBytes(a);
        var bytesB = Encoding.ASCII.GetBytes(b);
        return CryptographicOperations.FixedTimeEquals(bytesA, bytesB);
    }

    private sealed class Entry(string bodySha256)
    {
        public string BodySha256 { get; } = bodySha256;
        public int TransientAttemptCount { get; set; }
        public int ReplayCount { get; set; }
        public StoredOutcome? StoredOutcome { get; set; }
    }

    private sealed record StoredOutcome(
        int StatusCode,
        MockTtnInvoiceRegisteredResponse? RegisteredResponse,
        MockTtnErrorResponse? ErrorResponse);
}
