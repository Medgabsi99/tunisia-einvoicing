namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

public sealed record SignedInvoiceSubmissionDocumentDto(
    Guid InvoiceId,
    string Status,
    string? InvoiceNumber,
    byte[] SignedDocumentBytes,
    DateTimeOffset? SignedAt,
    string? SignerCertificateThumbprint,
    string? SignerKind);

public sealed record RegisterInvoiceReceiptCommand(
    Guid InvoiceId,
    string RegistrationReference,
    string DocumentSha256,
    DateTimeOffset RegisteredAt,
    string Receipt,
    string GatewayKeyId);

public sealed record RejectInvoiceSubmissionCommand(
    Guid InvoiceId,
    string RejectionCode,
    DateTimeOffset RejectedAt);

/// <summary>
/// Cross-module contract exposed by Invoicing so the Submission module can atomically
/// enqueue signed invoices and persist verified TTN gateway outcomes without referencing
/// Invoicing implementation internals or calling IgnoreQueryFilters (ADR 0001).
/// </summary>
public interface IInvoiceSubmissionStateService
{
    Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task MarkSubmittedAsync(
        Guid invoiceId,
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken = default);

    Task MarkRegisteredAsync(
        RegisterInvoiceReceiptCommand command,
        CancellationToken cancellationToken = default);

    Task MarkRejectedAsync(
        RejectInvoiceSubmissionCommand command,
        CancellationToken cancellationToken = default);
}
