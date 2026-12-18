namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Errors;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Api.Validation;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;

public static partial class InvoiceEndpoints
{
    private const string LoggerCategory = "TunisiaEInvoicing.Api.Endpoints.InvoiceEndpoints";

    [GeneratedRegex("^[A-Z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeInvoiceNumberRegex();

    private static readonly Action<ILogger, Exception?> LogCreateUnhandled =
        LoggerMessage.Define(LogLevel.Error, new EventId(301, "CreateDraftUnhandled"), "Unhandled failure during POST /api/v1/invoices");

    private static readonly Action<ILogger, int, string, Exception?> LogCreateRejected =
        LoggerMessage.Define<int, string>(LogLevel.Warning, new EventId(302, "CreateDraftRejected"), "Rejected draft creation with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, string, Exception?> LogCreateIdempotencyKey =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(310, "CreateDraftIdempotencyKey"), "Processing draft creation with IdempotencyKey {IdempotencyKey}");

    private static readonly Action<ILogger, string, Exception?> LogCreditNoteIdempotencyKey =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(311, "CreditNoteIdempotencyKey"), "Processing credit note creation with IdempotencyKey {IdempotencyKey}");

    private static readonly Action<ILogger, Guid, Exception?> LogUpdateUnhandled =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(303, "ReplaceDraftUnhandled"), "Unhandled failure during PUT /api/v1/invoices/{InvoiceId}");

    private static readonly Action<ILogger, Guid, int, string, Exception?> LogUpdateRejected =
        LoggerMessage.Define<Guid, int, string>(LogLevel.Warning, new EventId(304, "ReplaceDraftRejected"), "Rejected draft update for invoice {InvoiceId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogIssueRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(305, "IssueRejected"), "Issue rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogIssueSucceeded =
        LoggerMessage.Define<Guid, Guid, string>(LogLevel.Information, new EventId(306, "IssueSucceeded"), "Issued invoice {InvoiceId} for tenant {TenantId} with status {Status}");

    private static readonly Action<ILogger, Guid, Guid, Exception?> LogIssueUnhandled =
        LoggerMessage.Define<Guid, Guid>(LogLevel.Error, new EventId(307, "IssueUnhandled"), "Unhandled failure while issuing invoice {InvoiceId} for tenant {TenantId}");

    private static readonly Action<ILogger, Guid, Exception?> LogCreditNoteUnhandled =
        LoggerMessage.Define<Guid>(LogLevel.Error, new EventId(308, "CreditNoteUnhandled"), "Unhandled failure while creating credit note for original {OriginalInvoiceId}");

    private static readonly Action<ILogger, Guid, int, string, Exception?> LogCreditNoteRejected =
        LoggerMessage.Define<Guid, int, string>(LogLevel.Warning, new EventId(309, "CreditNoteRejected"), "Rejected credit note draft creation for original {OriginalInvoiceId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSignRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(312, "SignRejected"), "Signing rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSignFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(313, "SignFailed"), "Signing failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogSignSucceeded =
        LoggerMessage.Define<Guid, Guid, string>(LogLevel.Information, new EventId(314, "SignSucceeded"), "Signed invoice {InvoiceId} for tenant {TenantId} with signer kind {SignerKind}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSignedDocumentDownloadRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(315, "SignedDocumentDownloadRejected"), "Signed document download rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSignedDocumentDownloadFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(316, "SignedDocumentDownloadFailed"), "Signed document download failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogSignEtagReadFailed =
        LoggerMessage.Define<Guid, Guid, string>(LogLevel.Warning, new EventId(317, "SignEtagReadFailed"), "Post-sign ETag lookup failed for invoice {InvoiceId} tenant {TenantId} with {ExceptionType}; omitting ETag header");

    private static readonly Action<ILogger, Guid, Guid, Exception?> LogSignEtagReadNull =
        LoggerMessage.Define<Guid, Guid>(LogLevel.Warning, new EventId(318, "SignEtagReadNull"), "Post-sign ETag lookup returned null for invoice {InvoiceId} tenant {TenantId}; omitting ETag header");

    private static readonly Action<ILogger, Guid, Guid, Guid, Exception?> LogSubmitSucceeded =
        LoggerMessage.Define<Guid, Guid, Guid>(LogLevel.Information, new EventId(319, "SubmitSucceeded"), "Queued submission {SubmissionId} for invoice {InvoiceId} tenant {TenantId}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSubmitRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(320, "SubmitRejected"), "Submission enqueue rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSubmitFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(321, "SubmitFailed"), "Submission enqueue failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogSubmitEtagReadFailed =
        LoggerMessage.Define<Guid, Guid, string>(LogLevel.Warning, new EventId(322, "SubmitEtagReadFailed"), "Post-submit ETag lookup failed for invoice {InvoiceId} tenant {TenantId} with {ExceptionType}; omitting ETag header");

    private static readonly Action<ILogger, Guid, Guid, Exception?> LogSubmitEtagReadNull =
        LoggerMessage.Define<Guid, Guid>(LogLevel.Warning, new EventId(323, "SubmitEtagReadNull"), "Post-submit ETag lookup returned null for invoice {InvoiceId} tenant {TenantId}; omitting ETag header");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogSubmissionStatusFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(324, "SubmissionStatusFailed"), "Submission status query failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogRegistrationReceiptRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(325, "RegistrationReceiptRejected"), "Registration receipt request rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogRegistrationReceiptFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(326, "RegistrationReceiptFailed"), "Registration receipt lookup failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogPdfDownloadRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(327, "PdfDownloadRejected"), "PDF download rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogPdfDownloadFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(328, "PdfDownloadFailed"), "PDF download failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, Guid, int, Exception?> LogResubmitSucceeded =
        LoggerMessage.Define<Guid, Guid, Guid, int>(LogLevel.Information, new EventId(329, "ResubmitSucceeded"), "Resubmitted submission {SubmissionId} for invoice {InvoiceId} tenant {TenantId} (resubmit #{ResubmitCount})");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogResubmitRejected =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Warning, new EventId(330, "ResubmitRejected"), "Submission resubmit rejected for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogResubmitFailed =
        LoggerMessage.Define<Guid, Guid, int, string>(LogLevel.Error, new EventId(331, "ResubmitFailed"), "Submission resubmit failed for invoice {InvoiceId} tenant {TenantId} with status {StatusCode} code {Code}");

    public static IEndpointRouteBuilder MapInvoiceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/invoices");

        // 1. POST /api/v1/invoices (create draft invoice)
        group.MapPost("/", async (
            HttpContext httpContext,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            var idemStatus = IdempotencyRequestHasher.TryParseHeader(httpContext.Request, out var idempotencyKey);
            if (idemStatus == IdempotencyHeaderStatus.Invalid)
            {
                return InvalidIdempotencyKeyProblem(httpContext.Request.Path);
            }

            var parse = await StrictJsonBodyParser.ParseRequiredAsync<CreateDraftInvoiceHttpRequest>(
                httpContext.Request,
                cancellationToken);

            if (!parse.IsSuccess)
            {
                return BuildParseError(parse, httpContext.Request.Path);
            }

            var req = parse.Value!;
            var validationErrors = InvoiceRequestValidator.ValidateCreateDraft(req);
            if (validationErrors.Count > 0)
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(validationErrors, instance: httpContext.Request.Path);
            }

            var logger = loggerFactory.CreateLogger(LoggerCategory);
            string? requestHash = null;
            if (idempotencyKey is not null)
            {
                LogCreateIdempotencyKey(logger, idempotencyKey, null);
                requestHash = IdempotencyRequestHasher.ComputeCreateInvoiceHash(req);
            }

            var command = new CreateDraftInvoiceCommand(
                req.IssueDate!.Value,
                new InvoiceCustomerCommand(
                    req.Customer!.Name!.Trim(),
                    req.Customer.Address!.Trim(),
                    string.IsNullOrWhiteSpace(req.Customer.MatriculeFiscal) ? null : req.Customer.MatriculeFiscal.Trim()),
                req.Lines!.Select(l => new InvoiceLineCommand(
                    l.Description!.Trim(),
                    l.Quantity!.Value,
                    l.UnitPriceExclTax!.Value,
                    l.VatRate!.Value)).ToList(),
                idempotencyKey,
                requestHash);

            try
            {
                var result = await invoiceService.CreateDraftAsync(command, cancellationToken);
                httpContext.Response.Headers.ETag = InvoiceEtag.Format(result.Invoice.ConcurrencyToken);
                if (result.IsReplayed)
                {
                    httpContext.Response.Headers[IdempotencyRequestHasher.ReplayedHeaderName] = "true";
                }

                var location = $"/api/v1/invoices/{result.Invoice.Id}";
                return Results.Created(location, MapToDetailResponse(result.Invoice));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= 500)
                {
                    LogCreateUnhandled(logger, ex);
                }
                else
                {
                    LogCreateRejected(logger, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:create")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("CreateDraftInvoice")
        .WithSummary("Creates a new draft invoice using the tenant supplier profile and optional Idempotency-Key.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(CreateDraftInvoiceHttpRequest),
            SuccessStatusCode: 201,
            SuccessResponseType: typeof(InvoiceDetailResponse),
            RequestHeaders: [IdempotencyRequestHasher.HeaderName],
            ResponseHeaders: ["Location", "ETag", IdempotencyRequestHasher.ReplayedHeaderName],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid JSON, unknown/forbidden properties, invalid Idempotency-Key format, or validation errors.", ["request.malformed_json", "request.unknown_property", "request.invalid_idempotency_key", "request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:create policy.", []),
                [409] = ("Request with identical Idempotency-Key is currently in progress (emits Retry-After: 1).", ["idempotency.in_progress"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [422] = ("Missing tenant supplier profile, future issueDate beyond tolerance, invalid matricule fiscal, unknown VAT rate, or idempotency key mismatch.", ["tenant.supplier_profile_missing", "invoice.issue_date_in_future", "invoice.invalid_matricule_fiscal", "invoice.validation_failed", "tax.calculation_failed", "idempotency.key_reuse_mismatch"])
            }));

        // 2. GET /api/v1/invoices/{id}
        group.MapGet("/{id}", async (
            string id,
            HttpContext httpContext,
            IInvoiceApplicationService invoiceService,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var detail = await invoiceService.GetByIdAsync(invoiceId, cancellationToken);
            if (detail is null)
            {
                return NotFoundInvoice(httpContext.Request.Path);
            }

            httpContext.Response.Headers.ETag = InvoiceEtag.Format(detail.ConcurrencyToken);
            return Results.Ok(MapToDetailResponse(detail));
        })
        .RequireAuthorization("invoice:read")
        .WithName("GetInvoiceById")
        .WithSummary("Retrieves a single invoice or credit note for the current tenant.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(InvoiceDetailResponse),
            ResponseHeaders: ["ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid invoice identifier.", ["request.invalid_id"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"])
            }));

        // 3. GET /api/v1/invoices
        group.MapGet("/", async (
            HttpContext httpContext,
            IInvoiceApplicationService invoiceService,
            CancellationToken cancellationToken) =>
        {
            if (!InvoiceRequestValidator.TryParseInvoiceListQuery(httpContext.Request.Query, out var listQuery, out var errors))
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(errors, instance: httpContext.Request.Path);
            }

            var pageResult = await invoiceService.ListAsync(listQuery!, cancellationToken);
            var responseItems = pageResult.Items.Select(MapToSummaryResponse).ToList();

            return Results.Ok(new PagedResponse<InvoiceSummaryResponse>(
                responseItems,
                pageResult.Page,
                pageResult.PageSize,
                pageResult.Total));
        })
        .RequireAuthorization("invoice:read")
        .WithName("ListInvoices")
        .WithSummary("Lists tenant invoices with filtering, deterministic sorting, and paging.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(PagedResponse<InvoiceSummaryResponse>),
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid paging or filter query parameters.", ["request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", [])
            }));

        // 4. PUT /api/v1/invoices/{id} (replace a Draft invoice; If-Match required)
        group.MapPut("/{id}", async (
            string id,
            HttpContext httpContext,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var ifMatchStatus = InvoiceEtag.TryParseIfMatch(httpContext.Request, out var expectedVersion);
            if (ifMatchStatus == IfMatchStatus.Missing)
            {
                return InvoiceProblemDetailsMapper.ToHttpResult(
                    new MappedProblem(
                        StatusCodes.Status428PreconditionRequired,
                        "https://tools.ietf.org/html/rfc6585#section-3",
                        "Precondition Required",
                        "The If-Match header is required when updating a draft invoice.",
                        "invoice.precondition_required"),
                    httpContext.Request.Path);
            }

            if (ifMatchStatus == IfMatchStatus.InvalidOrWeak)
            {
                return InvoiceProblemDetailsMapper.ToHttpResult(
                    new MappedProblem(
                        StatusCodes.Status412PreconditionFailed,
                        "https://tools.ietf.org/html/rfc9110#section-15.5.13",
                        "Precondition Failed",
                        "The supplied If-Match ETag is invalid or does not match.",
                        "invoice.precondition_failed"),
                    httpContext.Request.Path);
            }

            var parse = await StrictJsonBodyParser.ParseRequiredAsync<ReplaceDraftInvoiceHttpRequest>(
                httpContext.Request,
                cancellationToken);

            if (!parse.IsSuccess)
            {
                return BuildParseError(parse, httpContext.Request.Path);
            }

            var req = parse.Value!;
            var validationErrors = InvoiceRequestValidator.ValidateReplaceDraft(req);
            if (validationErrors.Count > 0)
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(validationErrors, instance: httpContext.Request.Path);
            }

            var command = new ReplaceDraftInvoiceCommand(
                invoiceId,
                expectedVersion,
                req.IssueDate!.Value,
                new InvoiceCustomerCommand(
                    req.Customer!.Name!.Trim(),
                    req.Customer.Address!.Trim(),
                    string.IsNullOrWhiteSpace(req.Customer.MatriculeFiscal) ? null : req.Customer.MatriculeFiscal.Trim()),
                req.Lines!.Select(l => new InvoiceLineCommand(
                    l.Description!.Trim(),
                    l.Quantity!.Value,
                    l.UnitPriceExclTax!.Value,
                    l.VatRate!.Value)).ToList());

            try
            {
                var updated = await invoiceService.ReplaceDraftAsync(command, cancellationToken);
                if (updated is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                httpContext.Response.Headers.ETag = InvoiceEtag.Format(updated.ConcurrencyToken);
                return Results.Ok(MapToDetailResponse(updated));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var logger = loggerFactory.CreateLogger(LoggerCategory);
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= 500)
                {
                    LogUpdateUnhandled(logger, invoiceId, ex);
                }
                else
                {
                    LogUpdateRejected(logger, invoiceId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:create")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("ReplaceDraftInvoice")
        .WithSummary("Replaces a draft invoice using optimistic concurrency (If-Match) and re-snapshots supplier identity from the tenant profile.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(ReplaceDraftInvoiceHttpRequest),
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(InvoiceDetailResponse),
            RequestHeaders: ["If-Match"],
            RequireIfMatch: true,
            ResponseHeaders: ["ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id, JSON, unknown properties, or validation errors.", ["request.invalid_id", "request.malformed_json", "request.unknown_property", "request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:create policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is no longer in Draft state.", ["invoice.not_draft"]),
                [412] = ("Weak, wildcard, malformed, or stale If-Match ETag.", ["invoice.precondition_failed"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [422] = ("Missing tenant supplier profile, future issueDate beyond tolerance, invalid matricule fiscal, or unknown VAT rate.", ["tenant.supplier_profile_missing", "invoice.issue_date_in_future", "invoice.invalid_matricule_fiscal", "invoice.validation_failed", "tax.calculation_failed"]),
                [428] = ("Missing If-Match header.", ["invoice.precondition_required"])
            }));

        // 5. POST /api/v1/invoices/{id}/issue
        group.MapPost("/{id}/issue", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            IIssueInvoiceService issueInvoiceService,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var bodyCheck = await StrictJsonBodyParser.ParseOptionalEmptyObjectAsync(
                httpContext.Request,
                cancellationToken);

            if (!bodyCheck.IsSuccess)
            {
                return BuildParseError(bodyCheck, httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            try
            {
                var issueResult = await issueInvoiceService.IssueInvoiceAsync(
                    new IssueInvoiceCommand(tenantId, invoiceId),
                    cancellationToken);

                if (!issueResult.IsSuccess)
                {
                    var failureProblem = InvoiceProblemDetailsMapper.FromIssueResult(issueResult);
                    LogIssueRejected(logger, invoiceId, tenantId, failureProblem.StatusCode, failureProblem.Code, null);
                    return InvoiceProblemDetailsMapper.ToHttpResult(failureProblem, httpContext.Request.Path);
                }

                var issued = await invoiceService.GetByIdAsync(invoiceId, cancellationToken);
                if (issued is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                LogIssueSucceeded(logger, issued.Id, tenantId, issued.Status, null);

                httpContext.Response.Headers.ETag = InvoiceEtag.Format(issued.ConcurrencyToken);
                return Results.Ok(MapToDetailResponse(issued));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= 500)
                {
                    LogIssueUnhandled(logger, invoiceId, tenantId, ex);
                }
                else
                {
                    LogIssueRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:issue")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("IssueInvoice")
        .WithSummary("Atomically allocates a number, seals the business hash, and issues a draft invoice (protected by 409 not-draft).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(EmptyIssueHttpRequest),
            RequestBodyOptional: true,
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(InvoiceDetailResponse),
            ResponseHeaders: ["ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id or non-empty request payload.", ["request.invalid_id", "request.unknown_property", "request.malformed_json"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:issue policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is already issued or concurrently modified.", ["invoice.not_draft", "invoice.concurrency_conflict"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [422] = ("Missing tenant supplier profile, domain invariant, tax, sequence overflow (> 999,999), or credit-note balance violation.", ["tenant.supplier_profile_missing", "invoice.invalid_matricule_fiscal", "invoice.validation_failed", "invoice.number_sequence_overflow", "tax.calculation_failed", "credit_note.exceeds_balance", "credit_note.invalid_original_status", "credit_note.original_is_credit_note", "credit_note.original_not_found", "credit_note.validation_failed"])
            }));

        // 6. POST /api/v1/invoices/{id}/credit-notes
        group.MapPost("/{id}/credit-notes", async (
            string id,
            HttpContext httpContext,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var originalInvoiceId) || originalInvoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var idemStatus = IdempotencyRequestHasher.TryParseHeader(httpContext.Request, out var idempotencyKey);
            if (idemStatus == IdempotencyHeaderStatus.Invalid)
            {
                return InvalidIdempotencyKeyProblem(httpContext.Request.Path);
            }

            var parse = await StrictJsonBodyParser.ParseRequiredAsync<CreateCreditNoteDraftHttpRequest>(
                httpContext.Request,
                cancellationToken);

            if (!parse.IsSuccess)
            {
                return BuildParseError(parse, httpContext.Request.Path);
            }

            var req = parse.Value!;
            var validationErrors = InvoiceRequestValidator.ValidateCreateCreditNote(req);
            if (validationErrors.Count > 0)
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(validationErrors, instance: httpContext.Request.Path);
            }

            var logger = loggerFactory.CreateLogger(LoggerCategory);
            string? requestHash = null;
            if (idempotencyKey is not null)
            {
                LogCreditNoteIdempotencyKey(logger, idempotencyKey, null);
                requestHash = IdempotencyRequestHasher.ComputeCreateCreditNoteHash(originalInvoiceId, req);
            }

            var command = new CreateCreditNoteDraftCommand(
                originalInvoiceId,
                req.IssueDate!.Value,
                req.Lines!.Select(l => new InvoiceLineCommand(
                    l.Description!.Trim(),
                    l.Quantity!.Value,
                    l.UnitPriceExclTax!.Value,
                    l.VatRate!.Value)).ToList(),
                idempotencyKey,
                requestHash);

            try
            {
                var result = await invoiceService.CreateCreditNoteDraftAsync(command, cancellationToken);
                if (result is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                httpContext.Response.Headers.ETag = InvoiceEtag.Format(result.Invoice.ConcurrencyToken);
                if (result.IsReplayed)
                {
                    httpContext.Response.Headers[IdempotencyRequestHasher.ReplayedHeaderName] = "true";
                }

                var location = $"/api/v1/invoices/{result.Invoice.Id}";
                return Results.Created(location, MapToDetailResponse(result.Invoice));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= 500)
                {
                    LogCreditNoteUnhandled(logger, originalInvoiceId, ex);
                }
                else
                {
                    LogCreditNoteRejected(logger, originalInvoiceId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:create")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("CreateCreditNoteDraft")
        .WithSummary("Creates a draft credit note referencing an issued invoice with optional Idempotency-Key.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(CreateCreditNoteDraftHttpRequest),
            SuccessStatusCode: 201,
            SuccessResponseType: typeof(InvoiceDetailResponse),
            RequestHeaders: [IdempotencyRequestHasher.HeaderName],
            ResponseHeaders: ["Location", "ETag", IdempotencyRequestHasher.ReplayedHeaderName],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id, JSON, unknown properties, invalid Idempotency-Key format, or validation errors.", ["request.invalid_id", "request.malformed_json", "request.unknown_property", "request.invalid_idempotency_key", "request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:create policy.", []),
                [404] = ("Original invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Request with identical Idempotency-Key is currently in progress (emits Retry-After: 1).", ["idempotency.in_progress"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [422] = ("Invalid original status/kind, future issueDate beyond tolerance, unknown VAT rate, or idempotency key mismatch.", ["credit_note.invalid_original_status", "credit_note.original_is_credit_note", "invoice.issue_date_in_future", "tax.calculation_failed", "idempotency.key_reuse_mismatch"])
            }));

        // 7. POST /api/v1/invoices/{id}/sign
        group.MapPost("/{id}/sign", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            ISignInvoiceService signInvoiceService,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var bodyCheck = await StrictJsonBodyParser.ParseOptionalEmptyObjectAsync(
                httpContext.Request,
                cancellationToken);

            if (!bodyCheck.IsSuccess)
            {
                return BuildParseError(bodyCheck, httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            SignInvoiceResult signResult;
            try
            {
                signResult = await signInvoiceService.SignAsync(invoiceId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogSignFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogSignRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }

            LogSignSucceeded(logger, signResult.InvoiceId, tenantId, signResult.SignerKind, null);

            // ETag is best-effort after SignAsync has committed: never turn a signed invoice into 404/500 on ETag read failure.
            try
            {
                var signedInvoice = await invoiceService.GetByIdAsync(invoiceId, cancellationToken);
                if (signedInvoice is not null)
                {
                    httpContext.Response.Headers.ETag = InvoiceEtag.Format(signedInvoice.ConcurrencyToken);
                }
                else
                {
                    LogSignEtagReadNull(logger, signResult.InvoiceId, tenantId, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogSignEtagReadFailed(logger, signResult.InvoiceId, tenantId, ex.GetType().FullName ?? ex.GetType().Name, null);
            }

            return Results.Ok(new SignInvoiceResponse(
                signResult.InvoiceId,
                "Signed",
                signResult.SignedAt.ToUniversalTime(),
                signResult.SignerKind,
                signResult.SignerCertificateThumbprint));
        })
        .RequireAuthorization("invoice:issue")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("SignInvoice")
        .WithSummary("One-shot signs an Issued invoice into placeholder XML with an interim XMLDSig signature (NOT TEIF-compliant, NOT XAdES, NOT qualified, NOT TTN-accepted; no Idempotency-Key replay).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(EmptyIssueHttpRequest),
            RequestBodyOptional: true,
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(SignInvoiceResponse),
            ResponseHeaders: ["ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id or non-empty request payload.", ["request.invalid_id", "request.unknown_property", "request.malformed_json"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:issue policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is not in Issued state (including already-signed invoices; no Idempotency-Key replay).", ["invoice.not_issued"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [500] = ("Signing execution or sealed business content integrity check failed.", ["signing.failed", "invoice.integrity_check_failed"]),
                [503] = ("Signing key is unavailable for the authenticated tenant.", ["signing.key_unavailable"])
            }));

        // 8. GET /api/v1/invoices/{id}/signed-document
        group.MapGet("/{id}/signed-document", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            try
            {
                var document = await invoiceService.GetSignedDocumentAsync(invoiceId, cancellationToken);
                if (document is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                if (!SafeInvoiceNumberRegex().IsMatch(document.InvoiceNumber))
                {
                    LogSignedDocumentDownloadFailed(
                        logger,
                        invoiceId,
                        tenantId,
                        StatusCodes.Status500InternalServerError,
                        "server.internal_error",
                        null);

                    return InvoiceProblemDetailsMapper.ToHttpResult(
                        new MappedProblem(
                            StatusCodes.Status500InternalServerError,
                            "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                            "Internal Server Error",
                            "Invoice number format is invalid for attachment filename.",
                            "server.internal_error"),
                        httpContext.Request.Path);
                }

                return new SignedXmlDocumentResult(document.InvoiceNumber, document.SignedDocumentBytes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogSignedDocumentDownloadFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogSignedDocumentDownloadRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:read")
        .WithName("GetSignedInvoiceDocument")
        .WithSummary("Downloads stored placeholder XML bytes verbatim with an interim XMLDSig signature (NOT TEIF-compliant, NOT XAdES, NOT qualified, NOT TTN-accepted; no verification on read).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessContentType: "application/xml",
            SuccessIsBinaryOrTextPayload: true,
            ResponseHeaders: ["Content-Disposition", "Cache-Control", "X-Content-Type-Options", "X-Document-Profile"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid invoice identifier format.", ["request.invalid_id"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice has not been signed yet (Draft or Issued).", ["invoice.not_signed"]),
                [500] = ("Unexpected failure while retrieving the signed document.", ["server.internal_error"])
            }));

        // 9. POST /api/v1/invoices/{id}/submit
        group.MapPost("/{id}/submit", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            ISubmissionService submissionService,
            IInvoiceApplicationService invoiceService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var bodyCheck = await StrictJsonBodyParser.ParseOptionalEmptyObjectAsync(
                httpContext.Request,
                cancellationToken);

            if (!bodyCheck.IsSuccess)
            {
                return BuildParseError(bodyCheck, httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            SubmissionEnqueueResultDto enqueueResult;
            try
            {
                enqueueResult = await submissionService.EnqueueAsync(invoiceId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogSubmitFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogSubmitRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }

            LogSubmitSucceeded(logger, enqueueResult.SubmissionId, enqueueResult.InvoiceId, tenantId, null);

            // ETag is best-effort after EnqueueAsync has committed: never turn an enqueued submission into 404/500 on ETag read failure.
            try
            {
                var submittedInvoice = await invoiceService.GetByIdAsync(invoiceId, cancellationToken);
                if (submittedInvoice is not null)
                {
                    httpContext.Response.Headers.ETag = InvoiceEtag.Format(submittedInvoice.ConcurrencyToken);
                }
                else
                {
                    LogSubmitEtagReadNull(logger, enqueueResult.InvoiceId, tenantId, null);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogSubmitEtagReadFailed(logger, enqueueResult.InvoiceId, tenantId, ex.GetType().FullName ?? ex.GetType().Name, null);
            }

            var response = new SubmitInvoiceResponse(
                enqueueResult.InvoiceId,
                enqueueResult.SubmissionId,
                "Submitted",
                enqueueResult.State,
                enqueueResult.CreatedAt.ToUniversalTime());

            return Results.Accepted($"/api/v1/invoices/{enqueueResult.InvoiceId}/submission", response);
        })
        .RequireAuthorization("invoice:issue")
        .RequireRateLimiting(TunisiaEInvoicing.Api.Security.ApiRateLimitingPolicyNames.Expensive)
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("SubmitInvoice")
        .WithSummary("Queues a Signed invoice for asynchronous submission to the MOCK TTN gateway (MOCK gateway, NOT real El Fatoora/TTN; no Idempotency-Key replay).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(EmptyIssueHttpRequest),
            RequestBodyOptional: true,
            SuccessStatusCode: 202,
            SuccessResponseType: typeof(SubmitInvoiceResponse),
            ResponseHeaders: ["Location", "ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id or non-empty request payload.", ["request.invalid_id", "request.unknown_property", "request.malformed_json"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:issue policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is not Signed, is missing persisted signer identity, or has already been submitted (no Idempotency-Key replay).", ["submission.not_signed", "submission.already_submitted", "submission.signer_identity_missing"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [429] = ("Rate limit exceeded for expensive submission enqueue endpoint.", [TunisiaEInvoicing.Api.Security.ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode]),
                [500] = ("Unexpected failure while queuing submission.", ["server.internal_error"]),
                [503] = ("Submission gateway service is unavailable.", ["submission.gateway_unavailable"])
            }));

        // 9b. POST /api/v1/invoices/{id}/submission/resubmit
        group.MapPost("/{id}/submission/resubmit", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            ISubmissionService submissionService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var rawUserId = httpContext.User.FindFirst("sub")?.Value
                ?? httpContext.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;

            if (!Guid.TryParse(rawUserId, out var actorUserId) || actorUserId == Guid.Empty)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized",
                    detail: "Authenticated user identity is missing.",
                    instance: httpContext.Request.Path,
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.2");
            }

            var bodyCheck = await StrictJsonBodyParser.ParseOptionalEmptyObjectAsync(
                httpContext.Request,
                cancellationToken);

            if (!bodyCheck.IsSuccess)
            {
                return BuildParseError(bodyCheck, httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            SubmissionResubmitResultDto resubmitResult;
            try
            {
                resubmitResult = await submissionService.ResubmitAsync(invoiceId, actorUserId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogResubmitFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogResubmitRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }

            LogResubmitSucceeded(logger, resubmitResult.SubmissionId, resubmitResult.InvoiceId, tenantId, resubmitResult.ResubmitCount, null);

            var response = new ResubmitSubmissionResponse(
                resubmitResult.InvoiceId,
                resubmitResult.SubmissionId,
                "Submitted",
                resubmitResult.State,
                resubmitResult.ResubmitCount,
                resubmitResult.ResubmittedAt.ToUniversalTime(),
                resubmitResult.ResubmittedByUserId);

            return Results.Accepted($"/api/v1/invoices/{resubmitResult.InvoiceId}/submission", response);
        })
        .RequireAuthorization("submission:resubmit")
        .RequireRateLimiting(TunisiaEInvoicing.Api.Security.ApiRateLimitingPolicyNames.Expensive)
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("ResubmitInvoiceSubmission")
        .WithSummary("Admin-only endpoint to re-queue a DeadLettered submission back to Pending while reusing the existing Idempotency-Key (MOCK gateway, NOT real El Fatoora/TTN).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(EmptyIssueHttpRequest),
            RequestBodyOptional: true,
            SuccessStatusCode: 202,
            SuccessResponseType: typeof(ResubmitSubmissionResponse),
            ResponseHeaders: ["Location"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid id or non-empty request payload.", ["request.invalid_id", "request.unknown_property", "request.malformed_json"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks submission:resubmit policy (Admin only).", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Submission is not DeadLettered (Pending, InFlight, Succeeded, Rejected, or never submitted) or manual resubmit limit exceeded.", ["submission.not_resubmittable", "submission.max_resubmits_exceeded"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [429] = ("Rate limit exceeded for expensive submission resubmit endpoint.", [TunisiaEInvoicing.Api.Security.ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode]),
                [500] = ("Unexpected failure while resubmitting the submission.", ["server.internal_error"])
            }));

        // 10. GET /api/v1/invoices/{id}/submission
        group.MapGet("/{id}/submission", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            ISubmissionService submissionService,
            IInvoiceSubmissionStateService invoiceStateService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            try
            {
                var status = await submissionService.GetStatusAsync(invoiceId, cancellationToken);
                if (status is null)
                {
                    return NotFoundSubmission(httpContext.Request.Path);
                }

                var projection = await invoiceStateService.GetSubmissionProjectionAsync(invoiceId, cancellationToken);
                var nextAttemptAt = string.Equals(status.State, nameof(SubmissionState.Pending), StringComparison.Ordinal)
                    ? status.NextAttemptAt?.ToUniversalTime()
                    : null;

                httpContext.Response.Headers.CacheControl = "no-store";

                return Results.Ok(new SubmissionStatusResponse(
                    status.InvoiceId,
                    status.SubmissionId,
                    status.State,
                    status.AttemptCount,
                    nextAttemptAt,
                    status.LastErrorCode,
                    status.CreatedAt.ToUniversalTime(),
                    status.UpdatedAt.ToUniversalTime(),
                    projection?.RegistrationReference,
                    projection?.RegisteredAt?.ToUniversalTime(),
                    projection?.RejectionCode,
                    status.ResubmitCount,
                    status.LastResubmittedAt?.ToUniversalTime(),
                    status.LastResubmittedByUserId));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                LogSubmissionStatusFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:read")
        .WithName("GetInvoiceSubmissionStatus")
        .WithSummary("Gets asynchronous MOCK TTN submission status and invoice registration/rejection details (MOCK gateway, NOT real El Fatoora/TTN).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(SubmissionStatusResponse),
            ResponseHeaders: ["Cache-Control"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid invoice identifier format.", ["request.invalid_id"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Submission record missing or belongs to another tenant.", ["submission.not_found"]),
                [500] = ("Unexpected failure while retrieving submission status.", ["server.internal_error"])
            }));

        // 11. GET /api/v1/invoices/{id}/registration-receipt
        group.MapGet("/{id}/registration-receipt", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            IInvoiceSubmissionStateService invoiceStateService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            try
            {
                var receipt = await invoiceStateService.GetRegistrationReceiptAsync(invoiceId, cancellationToken);
                if (receipt is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                httpContext.Response.Headers["X-Mock-Ttn-Profile"] = "mock-v0";
                httpContext.Response.Headers["X-Mock-Ttn-Notice"] = "MOCK receipt, not a TTN countersignature";
                httpContext.Response.Headers.CacheControl = "no-store";
                httpContext.Response.Headers.XContentTypeOptions = "nosniff";

                return Results.Ok(new RegistrationReceiptResponse(
                    receipt.RegistrationReference,
                    receipt.RegisteredAt.ToUniversalTime(),
                    receipt.DocumentSha256,
                    receipt.GatewayKeyId,
                    receipt.Receipt));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogRegistrationReceiptFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogRegistrationReceiptRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:read")
        .WithName("GetInvoiceRegistrationReceipt")
        .WithSummary("Downloads the persisted MOCK TTN registration receipt JSON for a Registered invoice (MOCK receipt, NOT a real TTN countersignature; no verification on read).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(RegistrationReceiptResponse),
            ResponseHeaders: ["X-Mock-Ttn-Profile", "X-Mock-Ttn-Notice", "Cache-Control", "X-Content-Type-Options"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid invoice identifier format.", ["request.invalid_id"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is not in Registered state.", ["invoice.not_registered"]),
                [500] = ("Unexpected failure while retrieving registration receipt.", ["server.internal_error"])
            }));

        // 12. GET /api/v1/invoices/{id}/pdf
        group.MapGet("/{id}/pdf", async (
            string id,
            HttpContext httpContext,
            ITenantContext tenantContext,
            IInvoicePdfService pdfService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            if (!Guid.TryParse(id, out var invoiceId) || invoiceId == Guid.Empty)
            {
                return InvalidIdProblem(httpContext.Request.Path);
            }

            var tenantId = tenantContext.CurrentTenantId.Value;
            var logger = loggerFactory.CreateLogger(LoggerCategory);

            try
            {
                var pdf = await pdfService.GenerateInvoicePdfAsync(invoiceId, cancellationToken);
                if (pdf is null)
                {
                    return NotFoundInvoice(httpContext.Request.Path);
                }

                if (!SafeInvoiceNumberRegex().IsMatch(pdf.InvoiceNumber))
                {
                    LogPdfDownloadFailed(
                        logger,
                        invoiceId,
                        tenantId,
                        StatusCodes.Status500InternalServerError,
                        "server.internal_error",
                        null);

                    return InvoiceProblemDetailsMapper.ToHttpResult(
                        new MappedProblem(
                            StatusCodes.Status500InternalServerError,
                            "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                            "Internal Server Error",
                            "An unexpected error occurred.",
                            "server.internal_error"),
                        httpContext.Request.Path);
                }

                return new PdfDocumentResult(pdf.InvoiceNumber, pdf.PdfBytes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= StatusCodes.Status500InternalServerError)
                {
                    LogPdfDownloadFailed(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }
                else
                {
                    LogPdfDownloadRejected(logger, invoiceId, tenantId, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("invoice:read")
        .RequireRateLimiting(TunisiaEInvoicing.Api.Security.ApiRateLimitingPolicyNames.Expensive)
        .WithName("GetInvoicePdf")
        .WithSummary("Generates an on-demand informative PDF with a MOCK QR code (mock-v0) from persisted invoice data (NOT validated by TTN, NOT TEIF-compliant).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessContentType: "application/pdf",
            SuccessIsBinaryOrTextPayload: true,
            SuccessSchemaFormat: "binary",
            SuccessPayloadDescription: "On-demand PDF informative copy with a clearly labelled MOCK QR payload (mock-v0) and visible notice 'Document informatif – non validé par TTN / MOCK' (NOT TEIF-compliant and NOT validated by TTN).",
            ResponseHeaders: ["Content-Disposition", "Cache-Control", "X-Content-Type-Options"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid invoice identifier format.", ["request.invalid_id"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Invoice missing or belongs to another tenant.", ["invoice.not_found"]),
                [409] = ("Invoice is still in Draft status and has no legal number allocated.", ["invoice.draft_pdf_not_allowed"]),
                [422] = ("Invoice line count exceeds configured PDF line limit.", ["documents.pdf_line_limit_exceeded"]),
                [429] = ("Rate limit exceeded for expensive PDF rendering endpoint.", [TunisiaEInvoicing.Api.Security.ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode]),
                [500] = ("Unexpected failure or integrity mismatch while generating the PDF document.", ["server.internal_error", "invoice.integrity_check_failed"])
            }));

        return endpoints;
    }

    private static IResult InvalidIdempotencyKeyProblem(string? instance)
    {
        return InvoiceProblemDetailsMapper.ValidationProblem(
            new Dictionary<string, string[]>
            {
                [IdempotencyRequestHasher.HeaderName] = ["Idempotency-Key must be a single header value of 16-64 characters matching [A-Za-z0-9_-]."]
            },
            code: "request.invalid_idempotency_key",
            detail: "Invalid Idempotency-Key header format.",
            instance: instance);
    }

    private static IResult BuildParseError<T>(StrictJsonParseResult<T> parse, string? instance)
    {
        return InvoiceProblemDetailsMapper.ToHttpResult(
            new MappedProblem(
                parse.StatusCode,
                parse.StatusCode == StatusCodes.Status413PayloadTooLarge
                    ? "https://tools.ietf.org/html/rfc9110#section-15.5.14"
                    : "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                parse.StatusCode == StatusCodes.Status413PayloadTooLarge ? "Payload Too Large" : "Bad Request",
                parse.Detail!,
                parse.ErrorCode!,
                parse.Errors),
            instance);
    }

    private static IResult InvalidIdProblem(string? instance)
    {
        return InvoiceProblemDetailsMapper.ValidationProblem(
            new Dictionary<string, string[]> { ["id"] = ["Invoice id must be a valid non-empty GUID."] },
            code: "request.invalid_id",
            detail: "Invalid invoice identifier format.",
            instance: instance);
    }

    private static IResult NotFoundInvoice(string? instance)
    {
        return InvoiceProblemDetailsMapper.ToHttpResult(
            new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Invoice was not found.",
                "invoice.not_found"),
            instance);
    }

    private static IResult NotFoundSubmission(string? instance)
    {
        return InvoiceProblemDetailsMapper.ToHttpResult(
            new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Submission record was not found.",
                SubmissionNotFoundException.ErrorCode),
            instance);
    }

    private static InvoiceDetailResponse MapToDetailResponse(InvoiceDetailContractDto dto)
    {
        return new InvoiceDetailResponse(
            dto.Id,
            dto.Kind,
            dto.Status,
            dto.Number,
            dto.OriginalInvoiceNumber,
            dto.IssueDate,
            dto.IssuedAt,
            dto.SupplierMatriculeFiscal,
            new InvoiceCustomerResponse(dto.Customer.Name, dto.Customer.Address, dto.Customer.MatriculeFiscal),
            dto.Lines.Select(l => new InvoiceLineResponse(
                l.Id,
                l.Description,
                l.Quantity,
                l.UnitPriceExclTax,
                l.VatRate,
                l.NetAmount,
                l.VatAmount)).ToList(),
            MapTotalsResponse(dto.Totals),
            dto.ContentHash,
            dto.SupplierLegalName,
            dto.SupplierAddress,
            dto.SignedAt,
            dto.SubmittedAt,
            dto.RegisteredAt,
            dto.RegistrationReference,
            dto.RejectionCode);
    }

    private static InvoiceSummaryResponse MapToSummaryResponse(InvoiceSummaryContractDto dto)
    {
        return new InvoiceSummaryResponse(
            dto.Id,
            dto.Kind,
            dto.Status,
            dto.Number,
            dto.OriginalInvoiceNumber,
            dto.IssueDate,
            dto.IssuedAt,
            dto.SupplierMatriculeFiscal,
            new InvoiceCustomerResponse(dto.Customer.Name, dto.Customer.Address, dto.Customer.MatriculeFiscal),
            MapTotalsResponse(dto.Totals),
            dto.SupplierLegalName,
            dto.SupplierAddress,
            dto.SignedAt,
            dto.SubmittedAt,
            dto.RegisteredAt,
            dto.RegistrationReference,
            dto.RejectionCode);
    }

    private sealed class SignedXmlDocumentResult(string invoiceNumber, byte[] signedXmlBytes) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/xml; charset=utf-8";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{invoiceNumber}.xml\"";
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.XContentTypeOptions = "nosniff";
            httpContext.Response.Headers["X-Document-Profile"] = "placeholder-v0; interim-xmldsig";
            httpContext.Response.ContentLength = signedXmlBytes.Length;

            await httpContext.Response.Body.WriteAsync(signedXmlBytes, httpContext.RequestAborted);
        }
    }

    private sealed class PdfDocumentResult(string invoiceNumber, byte[] pdfBytes) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status200OK;
            httpContext.Response.ContentType = "application/pdf";
            httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{invoiceNumber}.pdf\"";
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.XContentTypeOptions = "nosniff";
            httpContext.Response.ContentLength = pdfBytes.Length;

            await httpContext.Response.Body.WriteAsync(pdfBytes, httpContext.RequestAborted);
        }
    }

    private static InvoiceTotalsResponse? MapTotalsResponse(InvoiceTotalsContractDto? totals)
    {
        if (totals is null)
        {
            return null;
        }

        return new InvoiceTotalsResponse(
            totals.VatSummaries.Select(v => new VatRateSummaryResponse(v.VatRate, v.TaxableAmount, v.VatAmount)).ToList(),
            totals.TotalExclTax,
            totals.TotalVat,
            totals.FiscalStamp,
            totals.TotalPayable);
    }
}
