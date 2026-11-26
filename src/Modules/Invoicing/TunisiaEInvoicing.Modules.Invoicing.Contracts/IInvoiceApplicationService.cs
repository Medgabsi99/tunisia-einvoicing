namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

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
    string SupplierMatriculeFiscal,
    InvoiceCustomerCommand Customer,
    IReadOnlyList<InvoiceLineCommand> Lines);

public sealed record ReplaceDraftInvoiceCommand(
    Guid InvoiceId,
    uint ExpectedVersion,
    DateOnly IssueDate,
    string SupplierMatriculeFiscal,
    InvoiceCustomerCommand Customer,
    IReadOnlyList<InvoiceLineCommand> Lines);

public sealed record CreateCreditNoteDraftCommand(
    Guid OriginalInvoiceId,
    DateOnly IssueDate,
    IReadOnlyList<InvoiceLineCommand> Lines);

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
    uint ConcurrencyToken);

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
    uint ConcurrencyToken);

public sealed record InvoicePageContractDto(
    IReadOnlyList<InvoiceSummaryContractDto> Items,
    int Page,
    int PageSize,
    int Total);

/// <summary>
/// Application service contract for tenant-scoped draft invoice and credit-note operations and queries (ADR 0006).
/// </summary>
public interface IInvoiceApplicationService
{
    Task<InvoiceDetailContractDto> CreateDraftAsync(
        CreateDraftInvoiceCommand command,
        CancellationToken cancellationToken = default);

    Task<InvoiceDetailContractDto?> GetByIdAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);

    Task<InvoicePageContractDto> ListAsync(
        InvoiceListQuery query,
        CancellationToken cancellationToken = default);

    Task<InvoiceDetailContractDto?> ReplaceDraftAsync(
        ReplaceDraftInvoiceCommand command,
        CancellationToken cancellationToken = default);

    Task<InvoiceDetailContractDto?> CreateCreditNoteDraftAsync(
        CreateCreditNoteDraftCommand command,
        CancellationToken cancellationToken = default);
}
