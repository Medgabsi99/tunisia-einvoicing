namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public sealed class IdempotencyOptions
{
    public const string SectionName = "Invoicing:Idempotency";

    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

public sealed record InvoiceCustomerCommand(
    string Name,
    string Address,
    string? MatriculeFiscal);

public sealed record InvoiceLineCommand(
    string Description,
    decimal Quantity,
    decimal UnitPriceExclTax,
    decimal VatRate);

public sealed record CreateDraftInvoiceCommand(
    DateOnly IssueDate,
    InvoiceCustomerCommand Customer,
    IReadOnlyList<InvoiceLineCommand> Lines,
    string? IdempotencyKey = null,
    string? RequestHash = null);

public sealed record ReplaceDraftInvoiceCommand(
    Guid InvoiceId,
    uint ExpectedVersion,
    DateOnly IssueDate,
    InvoiceCustomerCommand Customer,
    IReadOnlyList<InvoiceLineCommand> Lines);

public sealed record CreateCreditNoteDraftCommand(
    Guid OriginalInvoiceId,
    DateOnly IssueDate,
    IReadOnlyList<InvoiceLineCommand> Lines,
    string? IdempotencyKey = null,
    string? RequestHash = null);

public sealed record IdempotentCreateResult(
    InvoiceDetailContractDto Invoice,
    int ResponseStatus,
    bool IsReplayed);

public sealed record InvoiceListQuery(
    string? Status,
    string? Kind,
    DateOnly? IssueDateFrom,
    DateOnly? IssueDateTo,
    string? CustomerName,
    int Page = 1,
    int PageSize = 20);

public sealed record InvoiceCustomerContractDto(
    string Name,
    string Address,
    string? MatriculeFiscal);

public sealed record InvoiceLineContractDto(
    Guid Id,
    string Description,
    decimal Quantity,
    decimal UnitPriceExclTax,
    decimal VatRate,
    decimal NetAmount,
    decimal VatAmount);

public sealed record InvoiceVatSummaryContractDto(
    decimal VatRate,
    decimal TaxableAmount,
    decimal VatAmount);

public sealed record InvoiceTotalsContractDto(
    IReadOnlyList<InvoiceVatSummaryContractDto> VatSummaries,
    decimal TotalExclTax,
    decimal TotalVat,
    decimal FiscalStamp,
    decimal TotalPayable);

public sealed record InvoiceSummaryContractDto(
    Guid Id,
    string Kind,
    string Status,
    string? Number,
    string? OriginalInvoiceNumber,
    DateOnly IssueDate,
    DateTimeOffset? IssuedAt,
    string SupplierMatriculeFiscal,
    InvoiceCustomerContractDto Customer,
    InvoiceTotalsContractDto? Totals,
    uint ConcurrencyToken,
    string? SupplierLegalName = null,
    string? SupplierAddress = null,
    DateTimeOffset? SignedAt = null,
    DateTimeOffset? SubmittedAt = null,
    DateTimeOffset? RegisteredAt = null,
    string? RegistrationReference = null,
    string? RejectionCode = null);

public sealed record InvoiceDetailContractDto(
    Guid Id,
    string Kind,
    string Status,
    string? Number,
    string? OriginalInvoiceNumber,
    DateOnly IssueDate,
    DateTimeOffset? IssuedAt,
    string SupplierMatriculeFiscal,
    InvoiceCustomerContractDto Customer,
    IReadOnlyList<InvoiceLineContractDto> Lines,
    InvoiceTotalsContractDto? Totals,
    string? ContentHash,
    uint ConcurrencyToken,
    string? SupplierLegalName = null,
    string? SupplierAddress = null,
    DateTimeOffset? SignedAt = null,
    DateTimeOffset? SubmittedAt = null,
    DateTimeOffset? RegisteredAt = null,
    string? RegistrationReference = null,
    string? RejectionCode = null);

public sealed record InvoicePageContractDto(
    IReadOnlyList<InvoiceSummaryContractDto> Items,
    int Page,
    int PageSize,
    int Total);

public sealed record SignedDocumentDownloadContractDto(
    string InvoiceNumber,
    byte[] SignedDocumentBytes);

/// <summary>
/// Application service contract for tenant-scoped draft invoice and credit-note operations and queries (ADR 0006).
/// </summary>
public interface IInvoiceApplicationService
{
    Task<IdempotentCreateResult> CreateDraftAsync(
        CreateDraftInvoiceCommand command,
        CancellationToken cancellationToken = default);

    Task<InvoiceDetailContractDto?> GetByIdAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task<InvoicePageContractDto> ListAsync(
        InvoiceListQuery query,
        CancellationToken cancellationToken = default);

    Task<InvoiceDetailContractDto?> ReplaceDraftAsync(
        ReplaceDraftInvoiceCommand command,
        CancellationToken cancellationToken = default);

    Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(
        CreateCreditNoteDraftCommand command,
        CancellationToken cancellationToken = default);
}
