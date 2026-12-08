namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public sealed record InvoicePdfProjectionDto(
    Guid Id,
    string Kind,
    string Status,
    string Number,
    string? OriginalInvoiceNumber,
    DateOnly IssueDate,
    DateTimeOffset? IssuedAt,
    DateTimeOffset? SignedAt,
    DateTimeOffset? SubmittedAt,
    DateTimeOffset? RegisteredAt,
    string? RegistrationReference,
    DateTimeOffset? RejectedAt,
    string? RejectionCode,
    string SupplierMatriculeFiscal,
    string? SupplierLegalName,
    string? SupplierAddress,
    InvoiceCustomerContractDto Customer,
    IReadOnlyList<InvoiceLineContractDto> Lines,
    InvoiceTotalsContractDto Totals,
    string? DocumentSha256);

/// <summary>
/// Tenant-scoped, read-only projection for on-demand PDF + MOCK QR generation
/// without referencing Invoicing implementation internals or bypassing query filters (ADR 0001).
/// </summary>
public interface IInvoicePdfReadService
{
    Task<InvoicePdfProjectionDto?> GetPdfProjectionAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);
}
