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
    InvoiceCustomerRequest? Customer,
    IReadOnlyList<InvoiceLineRequest>? Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReplaceDraftInvoiceHttpRequest(
    DateOnly? IssueDate,
    InvoiceCustomerRequest? Customer,
    IReadOnlyList<InvoiceLineRequest>? Lines);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpsertTenantProfileHttpRequest(
    string? LegalName,
    string? MatriculeFiscal,
    string? Address);

public sealed record TenantProfileResponse(
    Guid TenantId,
    string LegalName,
    string MatriculeFiscal,
    string Address,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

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
    InvoiceTotalsResponse? Totals,
    string? SupplierLegalName = null,
    string? SupplierAddress = null,
    DateTimeOffset? SignedAt = null,
    DateTimeOffset? SubmittedAt = null,
    DateTimeOffset? RegisteredAt = null,
    string? RegistrationReference = null,
    string? RejectionCode = null);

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
    string? ContentHash,
    string? SupplierLegalName = null,
    string? SupplierAddress = null,
    DateTimeOffset? SignedAt = null,
    DateTimeOffset? SubmittedAt = null,
    DateTimeOffset? RegisteredAt = null,
    string? RegistrationReference = null,
    string? RejectionCode = null);

public sealed record SignInvoiceResponse(
    Guid InvoiceId,
    string Status,
    DateTimeOffset SignedAt,
    string SignerKind,
    string SignerCertificateThumbprint);

public sealed record SubmitInvoiceResponse(
    Guid InvoiceId,
    Guid SubmissionId,
    string Status,
    string SubmissionState,
    DateTimeOffset QueuedAt);

public sealed record ResubmitSubmissionResponse(
    Guid InvoiceId,
    Guid SubmissionId,
    string Status,
    string SubmissionState,
    int ResubmitCount,
    DateTimeOffset ResubmittedAt,
    Guid ResubmittedByUserId);

public sealed record SubmissionStatusResponse(
    Guid InvoiceId,
    Guid SubmissionId,
    string State,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    string? LastErrorCode,
    DateTimeOffset QueuedAt,
    DateTimeOffset UpdatedAt,
    string? RegistrationReference,
    DateTimeOffset? RegisteredAt,
    string? RejectionCode,
    int ResubmitCount = 0,
    DateTimeOffset? LastResubmittedAt = null,
    Guid? LastResubmittedByUserId = null);

public sealed record RegistrationReceiptResponse(
    string RegistrationReference,
    DateTimeOffset RegisteredAt,
    string DocumentSha256,
    string GatewayKeyId,
    string Receipt);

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

public sealed record AuditChainVerificationResponse(
    Guid TenantId,
    bool IsValid,
    long EntryCount,
    long? FirstSequenceNumber,
    long? LastSequenceNumber,
    string? HeadHash,
    long? BrokenSequenceNumber,
    string? FailureReason);
