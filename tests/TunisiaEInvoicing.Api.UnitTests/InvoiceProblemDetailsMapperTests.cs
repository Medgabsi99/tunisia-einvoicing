namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Api.Errors;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class InvoiceProblemDetailsMapperTests
{
    [Fact]
    public void FromException_InvoiceStateConflict_MapsTo409NotDraft()
    {
        var ex = new InvoiceStateConflictException("Issued", "Issue", "Not draft.");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal("invoice.not_draft", problem.Code);
    }

    [Fact]
    public void FromException_DraftConcurrency_MapsTo412PreconditionFailed()
    {
        var ex = new DraftConcurrencyException("Stale version");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status412PreconditionFailed, problem.StatusCode);
        Assert.Equal("invoice.precondition_failed", problem.Code);
    }

    [Fact]
    public void FromException_SubmissionResubmitExceptions_MapTo409WithSpecificCodes()
    {
        var notResubmittable = InvoiceProblemDetailsMapper.FromException(
            new SubmissionNotResubmittableException("Succeeded"));
        Assert.Equal(StatusCodes.Status409Conflict, notResubmittable.StatusCode);
        Assert.Equal("submission.not_resubmittable", notResubmittable.Code);

        var maxExceeded = InvoiceProblemDetailsMapper.FromException(
            new SubmissionMaxResubmitsExceededException(5));
        Assert.Equal(StatusCodes.Status409Conflict, maxExceeded.StatusCode);
        Assert.Equal("submission.max_resubmits_exceeded", maxExceeded.Code);
    }

    [Fact]
    public void FromException_NumberSequenceOverflow_MapsTo422WithOverflowCode()
    {
        var ex = new NumberSequenceOverflowException("FAC", 2026, 1_000_000, "Sequence overflow.");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("invoice.number_sequence_overflow", problem.Code);
    }

    [Fact]
    public void FromException_TaxCalculation_MapsTo422TaxCode()
    {
        var ex = new TaxCalculationException("Unknown VAT rate");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("tax.calculation_failed", problem.Code);
    }

    [Fact]
    public void FromException_InvoiceDomainValidation_MatriculeOnly_MapsTo422InvalidMatricule()
    {
        var ex = new InvoiceDomainValidationException(
            ["Supplier Matricule Fiscal is invalid: bad format."],
            "Validation failed.");

        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("invoice.invalid_matricule_fiscal", problem.Code);
        Assert.NotNull(problem.Errors);
        Assert.Contains("supplierMatriculeFiscal", problem.Errors.Keys);
    }

    [Theory]
    [InlineData("Credit note total exceeds the remaining creditable balance of the original invoice.", "credit_note.exceeds_balance")]
    [InlineData("Original invoice 'FAC-2026-000001' is in Draft/Rejected state (current status: Draft).", "credit_note.invalid_original_status")]
    [InlineData("Cannot issue a credit note against another credit note.", "credit_note.original_is_credit_note")]
    [InlineData("Original invoice 'FAC-2026-999999' was not found for tenant.", "credit_note.original_not_found")]
    [InlineData("Credit note customer must match original.", "credit_note.validation_failed")]
    public void FromException_CreditNoteValidation_MapsToSpecific422Codes(string message, string expectedCode)
    {
        var ex = new CreditNoteDomainValidationException(message);
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal(expectedCode, problem.Code);
    }

    [Fact]
    public void FromException_UnexpectedInvalidOperationException_MapsTo500WithoutInternalDetails()
    {
        var ex = new InvalidOperationException("Internal SQL constraint failed at line 42");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Equal("server.internal_error", problem.Code);
        Assert.DoesNotContain("SQL", problem.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Invoice not found or does not belong to the current tenant.", StatusCodes.Status404NotFound, "invoice.not_found")]
    [InlineData("Invoice is not in Draft state (current: Issued).", StatusCodes.Status409Conflict, "invoice.not_draft")]
    [InlineData("Invoice was concurrently modified.", StatusCodes.Status409Conflict, "invoice.concurrency_conflict")]
    public void FromIssueResult_CleanFailures_MapToExpectedStatusAndCode(string error, int expectedStatus, string expectedCode)
    {
        var result = new IssueInvoiceResult(false, null, error);
        var problem = InvoiceProblemDetailsMapper.FromIssueResult(result);

        Assert.Equal(expectedStatus, problem.StatusCode);
        Assert.Equal(expectedCode, problem.Code);
    }

    [Fact]
    public void FromException_PartBExceptions_MapToExpectedStatusAndCodes()
    {
        var profileMissing = InvoiceProblemDetailsMapper.FromException(new TenantSupplierProfileMissingException());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, profileMissing.StatusCode);
        Assert.Equal("tenant.supplier_profile_missing", profileMissing.Code);

        var locked = InvoiceProblemDetailsMapper.FromException(new TenantMatriculeLockedException());
        Assert.Equal(StatusCodes.Status409Conflict, locked.StatusCode);
        Assert.Equal("tenant.matricule_locked", locked.Code);

        var preReq = InvoiceProblemDetailsMapper.FromException(new TenantProfilePreconditionRequiredException());
        Assert.Equal(StatusCodes.Status428PreconditionRequired, preReq.StatusCode);
        Assert.Equal("invoice.precondition_required", preReq.Code);

        var futureDate = InvoiceProblemDetailsMapper.FromException(
            new InvoiceIssueDateInFutureException(new DateOnly(2026, 5, 12), new DateOnly(2026, 5, 11)));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, futureDate.StatusCode);
        Assert.Equal("invoice.issue_date_in_future", futureDate.Code);
        Assert.Contains("issueDate", futureDate.Errors!.Keys);

        var mismatch = InvoiceProblemDetailsMapper.FromException(new IdempotencyKeyMismatchException());
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, mismatch.StatusCode);
        Assert.Equal("idempotency.key_reuse_mismatch", mismatch.Code);

        var tenantMf = InvoiceProblemDetailsMapper.FromException(
            new InvoiceDomainValidationException(["Tenant Matricule Fiscal is invalid: bad structure."], "Invalid"));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, tenantMf.StatusCode);
        Assert.Equal("invoice.invalid_matricule_fiscal", tenantMf.Code);
        Assert.Contains("matriculeFiscal", tenantMf.Errors!.Keys);

        var profileConflict = InvoiceProblemDetailsMapper.FromException(new TenantProfileConflictException());
        Assert.Equal(StatusCodes.Status409Conflict, profileConflict.StatusCode);
        Assert.Equal("tenant.profile_conflict", profileConflict.Code);

        var inProgress = InvoiceProblemDetailsMapper.FromException(new IdempotencyInProgressException());
        Assert.Equal(StatusCodes.Status409Conflict, inProgress.StatusCode);
        Assert.Equal("idempotency.in_progress", inProgress.Code);
    }

    [Fact]
    public async System.Threading.Tasks.Task ToHttpResult_IdempotencyInProgress_SetsRetryAfterHeader()
    {
        var problem = InvoiceProblemDetailsMapper.FromException(new IdempotencyInProgressException());
        var result = InvoiceProblemDetailsMapper.ToHttpResult(problem, "/api/v1/invoices");

        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new System.IO.MemoryStream();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        ctx.RequestServices = services.BuildServiceProvider();

        await result.ExecuteAsync(ctx);

        Assert.Equal(StatusCodes.Status409Conflict, ctx.Response.StatusCode);
        Assert.Equal("1", ctx.Response.Headers.RetryAfter.ToString());
    }

    [Fact]
    public void FromException_SigningAndDownloadExceptions_MapToExpectedStatusAndGenericDetail()
    {
        var notFound = InvoiceProblemDetailsMapper.FromException(new InvoiceNotFoundException());
        Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);
        Assert.Equal("invoice.not_found", notFound.Code);

        var notIssued = InvoiceProblemDetailsMapper.FromException(new InvoiceNotIssuedException("Draft"));
        Assert.Equal(StatusCodes.Status409Conflict, notIssued.StatusCode);
        Assert.Equal("invoice.not_issued", notIssued.Code);
        Assert.DoesNotContain("Draft", notIssued.Detail, StringComparison.Ordinal);

        var notSigned = InvoiceProblemDetailsMapper.FromException(new InvoiceNotSignedException("Issued"));
        Assert.Equal(StatusCodes.Status409Conflict, notSigned.StatusCode);
        Assert.Equal("invoice.not_signed", notSigned.Code);
        Assert.DoesNotContain("Issued", notSigned.Detail, StringComparison.Ordinal);

        var keyUnavailable = InvoiceProblemDetailsMapper.FromException(
            new SigningKeyUnavailableException("Sensitive PFX path C:\\secrets\\tenant.pfx env SECRET_ENV thumbprint DEADBEEF"));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, keyUnavailable.StatusCode);
        Assert.Equal("signing.key_unavailable", keyUnavailable.Code);
        Assert.DoesNotContain("secrets", keyUnavailable.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".pfx", keyUnavailable.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET_ENV", keyUnavailable.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("DEADBEEF", keyUnavailable.Detail, StringComparison.Ordinal);

        var signFailed = InvoiceProblemDetailsMapper.FromException(new SigningFailedException());
        Assert.Equal(StatusCodes.Status500InternalServerError, signFailed.StatusCode);
        Assert.Equal("signing.failed", signFailed.Code);

        var integrityFailed = InvoiceProblemDetailsMapper.FromException(new InvoiceIntegrityException());
        Assert.Equal(StatusCodes.Status500InternalServerError, integrityFailed.StatusCode);
        Assert.Equal("invoice.integrity_check_failed", integrityFailed.Code);

        var subInvoiceNotFound = InvoiceProblemDetailsMapper.FromException(new SubmissionInvoiceNotFoundException());
        Assert.Equal(StatusCodes.Status404NotFound, subInvoiceNotFound.StatusCode);
        Assert.Equal("invoice.not_found", subInvoiceNotFound.Code);

        var subNotFound = InvoiceProblemDetailsMapper.FromException(new SubmissionNotFoundException());
        Assert.Equal(StatusCodes.Status404NotFound, subNotFound.StatusCode);
        Assert.Equal("submission.not_found", subNotFound.Code);

        var subNotSigned = InvoiceProblemDetailsMapper.FromException(new SubmissionNotSignedException("Issued"));
        Assert.Equal(StatusCodes.Status409Conflict, subNotSigned.StatusCode);
        Assert.Equal("submission.not_signed", subNotSigned.Code);
        Assert.DoesNotContain("Issued", subNotSigned.Detail, StringComparison.Ordinal);

        var alreadySubmitted = InvoiceProblemDetailsMapper.FromException(new SubmissionAlreadySubmittedException());
        Assert.Equal(StatusCodes.Status409Conflict, alreadySubmitted.StatusCode);
        Assert.Equal("submission.already_submitted", alreadySubmitted.Code);

        var signerMissing = InvoiceProblemDetailsMapper.FromException(new SubmissionSignerIdentityMissingException());
        Assert.Equal(StatusCodes.Status409Conflict, signerMissing.StatusCode);
        Assert.Equal("submission.signer_identity_missing", signerMissing.Code);

        var gatewayUnavailable = InvoiceProblemDetailsMapper.FromException(new SubmissionGatewayUnavailableException());
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, gatewayUnavailable.StatusCode);
        Assert.Equal("submission.gateway_unavailable", gatewayUnavailable.Code);
        Assert.Equal("Submission gateway service is currently unavailable.", gatewayUnavailable.Detail);

        var notRegistered = InvoiceProblemDetailsMapper.FromException(new InvoiceNotRegisteredException("Submitted"));
        Assert.Equal(StatusCodes.Status409Conflict, notRegistered.StatusCode);
        Assert.Equal("invoice.not_registered", notRegistered.Code);
        Assert.DoesNotContain("Submitted", notRegistered.Detail, StringComparison.Ordinal);

        var draftPdf = InvoiceProblemDetailsMapper.FromException(new InvoiceDraftPdfNotAllowedException());
        Assert.Equal(StatusCodes.Status409Conflict, draftPdf.StatusCode);
        Assert.Equal("invoice.draft_pdf_not_allowed", draftPdf.Code);

        var pdfLineLimit = InvoiceProblemDetailsMapper.FromException(new InvoicePdfLineLimitExceededException(500));
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, pdfLineLimit.StatusCode);
        Assert.Equal("documents.pdf_line_limit_exceeded", pdfLineLimit.Code);

        var integrityProblem = InvoiceProblemDetailsMapper.FromException(new InvoiceIntegrityException());
        Assert.Equal(StatusCodes.Status500InternalServerError, integrityProblem.StatusCode);
        Assert.Equal("invoice.integrity_check_failed", integrityProblem.Code);

        var pdfGenFailed = InvoiceProblemDetailsMapper.FromException(new InvoicePdfGenerationException("INTERNAL_PDF_STACK_SECRET"));
        Assert.Equal(StatusCodes.Status500InternalServerError, pdfGenFailed.StatusCode);
        Assert.Equal("server.internal_error", pdfGenFailed.Code);
        Assert.Equal("An unexpected error occurred.", pdfGenFailed.Detail);
        Assert.DoesNotContain("INTERNAL_PDF_STACK_SECRET", pdfGenFailed.Detail, StringComparison.Ordinal);

        var unexpected = InvoiceProblemDetailsMapper.FromException(new InvalidOperationException("SECRET_STACK_DETAIL_DO_NOT_LEAK"));
        Assert.Equal(StatusCodes.Status500InternalServerError, unexpected.StatusCode);
        Assert.Equal("server.internal_error", unexpected.Code);
        Assert.Equal("An unexpected error occurred.", unexpected.Detail);
        Assert.DoesNotContain("SECRET_STACK_DETAIL_DO_NOT_LEAK", unexpected.Detail, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(typeof(SigningFailedException), "signing.failed")]
    [InlineData(typeof(InvoiceIntegrityException), "invoice.integrity_check_failed")]
    public async Task PostSign_InternalFailures_ReturnHttp500ProblemDetailsWithExactCodeAndGenericDetail(
        Type exceptionType,
        string expectedCode)
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<ISignInvoiceService>(_ => new ThrowingSignService(exceptionType));
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "err@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        var response = await client.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/sign", null);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal(500, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedCode, root.GetProperty("code").GetString());
        Assert.DoesNotContain("Exception", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("System.", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubmissionEndpoints_Internal500And503_ReturnGenericProblemDetailsWithoutLeakingExceptionMessages()
    {
        const string secretMarker = "INTERNAL_DB_SECRET_DETAIL_9911";
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<ISubmissionService>(_ => new ThrowingSubmissionService(secretMarker));
                services.AddScoped<IInvoiceSubmissionStateService>(_ => new ThrowingReceiptReader(secretMarker));
                services.AddScoped<IInvoicePdfService>(_ => new ThrowingPdfService(secretMarker));
                services.AddScoped<IAuditChainVerificationService>(_ => new ThrowingAuditChainVerifier(secretMarker));
            });
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "sub-err@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var id = Guid.NewGuid();

        // POST /submit -> 500 generic
        var submitResp = await client.PostAsync($"/api/v1/invoices/{id}/submit", null);
        Assert.Equal(HttpStatusCode.InternalServerError, submitResp.StatusCode);
        var submitBody = await submitResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, submitBody, StringComparison.Ordinal);
        using (var submitDoc = JsonDocument.Parse(submitBody))
        {
            Assert.Equal("server.internal_error", submitDoc.RootElement.GetProperty("code").GetString());
            Assert.Equal("An unexpected error occurred.", submitDoc.RootElement.GetProperty("detail").GetString());
        }

        // POST /submission/resubmit -> 500 generic
        var resubmitResp = await client.PostAsync($"/api/v1/invoices/{id}/submission/resubmit", null);
        Assert.Equal(HttpStatusCode.InternalServerError, resubmitResp.StatusCode);
        var resubmitBody = await resubmitResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, resubmitBody, StringComparison.Ordinal);
        using (var resubmitDoc = JsonDocument.Parse(resubmitBody))
        {
            Assert.Equal("server.internal_error", resubmitDoc.RootElement.GetProperty("code").GetString());
            Assert.Equal("An unexpected error occurred.", resubmitDoc.RootElement.GetProperty("detail").GetString());
        }

        // GET /submission -> 500 generic
        var statusResp = await client.GetAsync($"/api/v1/invoices/{id}/submission");
        Assert.Equal(HttpStatusCode.InternalServerError, statusResp.StatusCode);
        var statusBody = await statusResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, statusBody, StringComparison.Ordinal);

        // GET /registration-receipt -> 500 generic
        var receiptResp = await client.GetAsync($"/api/v1/invoices/{id}/registration-receipt");
        Assert.Equal(HttpStatusCode.InternalServerError, receiptResp.StatusCode);
        var receiptBody = await receiptResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, receiptBody, StringComparison.Ordinal);

        // GET /pdf -> 500 generic without leaking exception details
        var pdfResp = await client.GetAsync($"/api/v1/invoices/{id}/pdf");
        Assert.Equal(HttpStatusCode.InternalServerError, pdfResp.StatusCode);
        Assert.Equal("application/problem+json", pdfResp.Content.Headers.ContentType?.MediaType);
        var pdfErrBody = await pdfResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, pdfErrBody, StringComparison.Ordinal);
        using var pdfErrDoc = JsonDocument.Parse(pdfErrBody);
        Assert.Equal("server.internal_error", pdfErrDoc.RootElement.GetProperty("code").GetString());
        Assert.Equal("An unexpected error occurred.", pdfErrDoc.RootElement.GetProperty("detail").GetString());

        // GET /audit/verify -> 500 generic without leaking exception details
        var auditVerifyResp = await client.GetAsync("/api/v1/audit/verify");
        Assert.Equal(HttpStatusCode.InternalServerError, auditVerifyResp.StatusCode);
        Assert.Equal("application/problem+json", auditVerifyResp.Content.Headers.ContentType?.MediaType);
        var auditVerifyBody = await auditVerifyResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secretMarker, auditVerifyBody, StringComparison.Ordinal);
        using var auditVerifyDoc = JsonDocument.Parse(auditVerifyBody);
        Assert.Equal("server.internal_error", auditVerifyDoc.RootElement.GetProperty("code").GetString());
        Assert.Equal("An unexpected error occurred.", auditVerifyDoc.RootElement.GetProperty("detail").GetString());
    }

    private sealed class ThrowingAuditChainVerifier(string marker) : IAuditChainVerificationService
    {
        public Task<AuditChainVerificationResult> VerifyCurrentTenantAsync(CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);
    }

    private sealed class ThrowingPdfService(string marker) : IInvoicePdfService
    {
        public Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvoicePdfGenerationException(marker);
    }

    private sealed class ThrowingSubmissionService(string marker) : ISubmissionService
    {
        public Task<SubmissionEnqueueResultDto> EnqueueAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task<SubmissionResubmitResultDto> ResubmitAsync(Guid invoiceId, Guid actorUserId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task<SubmissionStatusDto?> GetStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);
    }

    private sealed class ThrowingReceiptReader(string marker) : IInvoiceSubmissionStateService
    {
        public Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task<string?> GetInvoiceStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task MarkSubmittedAsync(Guid invoiceId, DateTimeOffset submittedAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task MarkRegisteredAsync(RegisterInvoiceReceiptCommand command, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task MarkRejectedAsync(RejectInvoiceSubmissionCommand command, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);

        public Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException(marker);
    }

    private sealed class ThrowingSignService(Type exceptionType) : ISignInvoiceService
    {
        public Task<SignInvoiceResult> SignAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            throw (Exception)Activator.CreateInstance(exceptionType)!;
        }
    }
}
