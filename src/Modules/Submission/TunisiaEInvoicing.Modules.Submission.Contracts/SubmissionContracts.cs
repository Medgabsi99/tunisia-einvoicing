namespace TunisiaEInvoicing.Modules.Submission.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

public enum SubmissionState
{
    Pending = 1,
    InFlight = 2,
    Succeeded = 3,
    Rejected = 4,
    DeadLettered = 5
}

public sealed record SubmissionEnqueueResultDto(
    Guid SubmissionId,
    Guid InvoiceId,
    string State,
    DateTimeOffset CreatedAt);

public sealed record SubmissionResubmitResultDto(
    Guid SubmissionId,
    Guid InvoiceId,
    string State,
    int ResubmitCount,
    DateTimeOffset ResubmittedAt,
    Guid ResubmittedByUserId);

public sealed record SubmissionStatusDto(
    Guid SubmissionId,
    Guid InvoiceId,
    string State,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    DateTimeOffset? LeaseExpiresAt,
    string? LastErrorCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    int ResubmitCount = 0,
    DateTimeOffset? LastResubmittedAt = null,
    Guid? LastResubmittedByUserId = null);

public sealed record ReceiptVerificationResult(
    bool IsValid,
    string? FailureCode,
    string? RegistrationReference,
    string? DocumentSha256,
    DateTimeOffset? RegisteredAt,
    string? GatewayKeyId)
{
    public static ReceiptVerificationResult Valid(
        string registrationReference,
        string documentSha256,
        DateTimeOffset registeredAt,
        string gatewayKeyId)
        => new(true, null, registrationReference, documentSha256, registeredAt, gatewayKeyId);

    public static ReceiptVerificationResult Invalid(string failureCode)
        => new(false, failureCode, null, null, null, null);
}

public interface ISubmissionService
{
    Task<SubmissionEnqueueResultDto> EnqueueAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task<SubmissionResubmitResultDto> ResubmitAsync(
        Guid invoiceId,
        Guid actorUserId,
        CancellationToken cancellationToken = default);

    Task<SubmissionStatusDto?> GetStatusAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Strictly verifies compact JWS-like MOCK receipts from the Mock TTN Gateway (mock-ttn-receipt-v0).
/// Explicitly NOT a real TTN/El Fatoora trust-chain or XAdES verification.
/// </summary>
public interface IMockTtnReceiptVerifier
{
    Task<ReceiptVerificationResult> VerifyAsync(
        string compactReceipt,
        string expectedDocumentSha256,
        DateTimeOffset signedAt,
        CancellationToken cancellationToken = default);
}
