namespace TunisiaEInvoicing.Api.Contracts.Invoices;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceCustomerRequest(
    string? Name,
    string? Address,
    string? MatriculeFiscal);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record InvoiceLineRequest(
    string? Description,
    decimal? Quantity,
    decimal? UnitPriceExclTax,
    decimal? VatRate);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateDraftInvoiceHttpRequest(
    DateOnly? IssueDate,
    string? SupplierMatriculeFiscal,
    InvoiceCustomerRequest? Customer,
    IReadOnlyList<InvoiceLineRequest>? Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplaceDraftInvoiceHttpRequest(
    DateOnly? IssueDate,
    string? SupplierMatriculeFiscal,
    InvoiceCustomerRequest? Customer,
    IReadOnlyList<InvoiceLineRequest>? Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CreateCreditNoteDraftHttpRequest(
    DateOnly? IssueDate,
    IReadOnlyList<InvoiceLineRequest>? Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmptyIssueHttpRequest;

public sealed record InvoiceCustomerResponse(
    string Name,
    string Address,
    string? MatriculeFiscal);

public sealed record InvoiceLineResponse(
    Guid Id,
    string Description,
    decimal Quantity,
    decimal UnitPriceExclTax,
    decimal VatRate,
    decimal NetAmount,
    decimal VatAmount);

public sealed record VatRateSummaryResponse(
    decimal VatRate,
    decimal TaxableAmount,
    decimal VatAmount);

public sealed record InvoiceTotalsResponse(
    IReadOnlyList<VatRateSummaryResponse> VatSummaries,
    decimal TotalExclTax,
    decimal TotalVat,
    decimal FiscalStamp,
    decimal TotalPayable);

public sealed record InvoiceSummaryResponse(
    Guid Id,
    string Kind,
    string Status,
    string? Number,
    string? OriginalInvoiceNumber,
    DateOnly IssueDate,
    DateTimeOffset? IssuedAt,
    string SupplierMatriculeFiscal,
    InvoiceCustomerResponse Customer,
    InvoiceTotalsResponse? Totals);

public sealed record InvoiceDetailResponse(
    Guid Id,
    string Kind,
    string Status,
    string? Number,
    string? OriginalInvoiceNumber,
    DateOnly IssueDate,
    DateTimeOffset? IssuedAt,
    string SupplierMatriculeFiscal,
    InvoiceCustomerResponse Customer,
    IReadOnlyList<InvoiceLineResponse> Lines,
    InvoiceTotalsResponse? Totals,
    string? ContentHash);

public sealed record PagedResponse<T>(
    IReadOnlyList<T> Items,
    int Page,
    int PageSize,
    int Total);

public sealed record AuditLogItemResponse(
    Guid Id,
    string EntityType,
    string EntityId,
    string Action,
    string? Details,
    DateTimeOffset Timestamp);
