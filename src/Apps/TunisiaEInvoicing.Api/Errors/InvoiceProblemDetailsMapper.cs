namespace TunisiaEInvoicing.Api.Errors;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

public sealed record MappedProblem(
    int StatusCode,
    string Type,
    string Title,
    string Detail,
    string Code,
    Dictionary<string, string[]>? Errors = null);

/// <summary>
/// Maps IssueInvoiceService results and Invoicing/Taxation contract exceptions
/// to deterministic RFC 9110 ProblemDetails with stable machine-readable "code" extensions.
/// </summary>
public static class InvoiceProblemDetailsMapper
{
    public static MappedProblem FromException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            TenantProfilePreconditionRequiredException preEx => new MappedProblem(
                StatusCodes.Status428PreconditionRequired,
                "https://tools.ietf.org/html/rfc6585#section-3",
                "Precondition Required",
                preEx.Message,
                "invoice.precondition_required"),

            DraftConcurrencyException => new MappedProblem(
                StatusCodes.Status412PreconditionFailed,
                "https://tools.ietf.org/html/rfc9110#section-15.5.13",
                "Precondition Failed",
                "The resource was modified by another request. Fetch the latest representation and retry with its ETag.",
                "invoice.precondition_failed"),

            TenantMatriculeLockedException lockEx => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                lockEx.Message,
                "tenant.matricule_locked"),

            TenantSupplierProfileMissingException profileEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                profileEx.Message,
                "tenant.supplier_profile_missing"),

            InvoiceIssueDateInFutureException dateEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                dateEx.Message,
                "invoice.issue_date_in_future",
                new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["issueDate"] = [dateEx.Message]
                }),

            TenantProfileConflictException conflictEx => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                conflictEx.Message,
                "tenant.profile_conflict"),

            IdempotencyInProgressException inProgEx => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                inProgEx.Message,
                "idempotency.in_progress"),

            IdempotencyKeyMismatchException idemEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                idemEx.Message,
                "idempotency.key_reuse_mismatch"),

            InvoiceStateConflictException stateEx => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                $"Operation cannot be performed because the invoice is in '{stateEx.CurrentStatus}' state.",
                "invoice.not_draft"),

            InvoiceNotFoundException => new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Invoice was not found.",
                InvoiceNotFoundException.ErrorCode),

            InvoiceNotIssuedException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Invoice cannot be signed because it is not in Issued state.",
                InvoiceNotIssuedException.ErrorCode),

            InvoiceNotSignedException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Signed document is not available because the invoice has not been signed yet.",
                InvoiceNotSignedException.ErrorCode),

            SigningKeyUnavailableException => new MappedProblem(
                StatusCodes.Status503ServiceUnavailable,
                "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                "Service Unavailable",
                "Signing key is currently unavailable for the tenant.",
                SigningKeyUnavailableException.ErrorCode),

            SigningFailedException => new MappedProblem(
                StatusCodes.Status500InternalServerError,
                "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                "Internal Server Error",
                "Invoice signing failed.",
                SigningFailedException.ErrorCode),

            InvoiceIntegrityException => new MappedProblem(
                StatusCodes.Status500InternalServerError,
                "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                "Internal Server Error",
                "Invoice business content integrity check failed.",
                InvoiceIntegrityException.ErrorCode),

            SubmissionInvoiceNotFoundException => new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Invoice was not found.",
                SubmissionInvoiceNotFoundException.ErrorCode),

            SubmissionNotFoundException => new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Submission record was not found.",
                SubmissionNotFoundException.ErrorCode),

            SubmissionNotSignedException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Invoice cannot be queued for submission because it is not in Signed state.",
                SubmissionNotSignedException.ErrorCode),

            SubmissionAlreadySubmittedException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Invoice has already been queued or submitted.",
                SubmissionAlreadySubmittedException.ErrorCode),

            SubmissionSignerIdentityMissingException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Signed invoice is missing persisted signer certificate identity.",
                SubmissionSignerIdentityMissingException.ErrorCode),

            SubmissionGatewayUnavailableException => new MappedProblem(
                StatusCodes.Status503ServiceUnavailable,
                "https://tools.ietf.org/html/rfc9110#section-15.6.4",
                "Service Unavailable",
                "Submission gateway service is currently unavailable.",
                SubmissionGatewayUnavailableException.ErrorCode),

            SubmissionNotResubmittableException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Submission cannot be resubmitted because it is not in DeadLettered state.",
                SubmissionNotResubmittableException.ErrorCode),

            SubmissionMaxResubmitsExceededException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Maximum number of manual resubmits for this invoice has been exceeded.",
                SubmissionMaxResubmitsExceededException.ErrorCode),

            InvoiceNotRegisteredException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "Registration receipt is unavailable because the invoice is not in Registered state.",
                InvoiceNotRegisteredException.ErrorCode),

            InvoiceDraftPdfNotAllowedException => new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "PDF generation is unavailable while the invoice is in Draft status because no legal invoice number has been allocated.",
                InvoiceDraftPdfNotAllowedException.ErrorCode),

            InvoicePdfLineLimitExceededException limitEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                $"PDF generation cannot render more than {limitEx.MaxLines} invoice lines.",
                InvoicePdfLineLimitExceededException.ErrorCode),

            InvoicePdfGenerationException => new MappedProblem(
                StatusCodes.Status500InternalServerError,
                "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                "Internal Server Error",
                "An unexpected error occurred.",
                InvoicePdfGenerationException.ErrorCode),

            NumberSequenceOverflowException overflowEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                overflowEx.Message,
                "invoice.number_sequence_overflow"),

            CreditNoteDomainValidationException cnEx => MapCreditNoteException(cnEx),

            InvoiceDomainValidationException invEx => MapInvoiceValidationException(invEx),

            TaxCalculationException taxEx => new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                taxEx.Message,
                "tax.calculation_failed"),

            _ => new MappedProblem(
                StatusCodes.Status500InternalServerError,
                "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                "Internal Server Error",
                "An unexpected error occurred.",
                "server.internal_error")
        };
    }

    public static MappedProblem FromIssueResult(IssueInvoiceResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var error = result.Error ?? string.Empty;

        if (error.Contains("not found", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status404NotFound,
                "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                "Not Found",
                "Invoice was not found.",
                "invoice.not_found");
        }

        if (error.Contains("concurrently modified", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status409Conflict,
                "https://tools.ietf.org/html/rfc9110#section-15.5.10",
                "Conflict",
                "The invoice was concurrently modified while issuing.",
                "invoice.concurrency_conflict");
        }

        return new MappedProblem(
            StatusCodes.Status409Conflict,
            "https://tools.ietf.org/html/rfc9110#section-15.5.10",
            "Conflict",
            "Invoice cannot be issued because it is not in Draft state.",
            "invoice.not_draft");
    }

    public static IResult ToHttpResult(MappedProblem problem, string? instance = null)
    {
        ArgumentNullException.ThrowIfNull(problem);

        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = problem.Code
        };

        if (problem.Errors is not null && problem.Errors.Count > 0)
        {
            extensions["errors"] = problem.Errors;
        }

        var result = Results.Problem(
            detail: problem.Detail,
            instance: instance,
            statusCode: problem.StatusCode,
            title: problem.Title,
            type: problem.Type,
            extensions: extensions);

        return string.Equals(problem.Code, "idempotency.in_progress", StringComparison.Ordinal)
            ? new RetryAfterProblemResult(result, "1")
            : result;
    }

    private sealed class RetryAfterProblemResult(IResult inner, string retryAfterSeconds) : IResult
    {
        public System.Threading.Tasks.Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.Headers.RetryAfter = retryAfterSeconds;
            return inner.ExecuteAsync(httpContext);
        }
    }

    public static IResult ValidationProblem(
        Dictionary<string, string[]> errors,
        string code = "request.validation_failed",
        string detail = "One or more validation errors occurred.",
        string? instance = null)
    {
        var extensions = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = code,
            ["errors"] = errors
        };

        return Results.Problem(
            detail: detail,
            instance: instance,
            statusCode: StatusCodes.Status400BadRequest,
            title: "Bad Request",
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
            extensions: extensions);
    }

    private static MappedProblem MapCreditNoteException(CreditNoteDomainValidationException ex)
    {
        var msg = ex.Message;

        if (msg.Contains("exceeds the remaining creditable balance", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                msg,
                "credit_note.exceeds_balance");
        }

        if (msg.Contains("is a credit note", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("against another credit note", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                msg,
                "credit_note.original_is_credit_note");
        }

        if (msg.Contains("Draft/Rejected", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("active issued state", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                msg,
                "credit_note.invalid_original_status");
        }

        if (msg.Contains("was not found", StringComparison.OrdinalIgnoreCase))
        {
            return new MappedProblem(
                StatusCodes.Status422UnprocessableEntity,
                "https://tools.ietf.org/html/rfc4918#section-11.2",
                "Unprocessable Entity",
                msg,
                "credit_note.original_not_found");
        }

        return new MappedProblem(
            StatusCodes.Status422UnprocessableEntity,
            "https://tools.ietf.org/html/rfc4918#section-11.2",
            "Unprocessable Entity",
            msg,
            "credit_note.validation_failed");
    }

    private static MappedProblem MapInvoiceValidationException(InvoiceDomainValidationException ex)
    {
        var hasMatriculeError = ex.Errors.Any(e =>
            e.Contains("Matricule Fiscal", StringComparison.OrdinalIgnoreCase));

        var code = hasMatriculeError && ex.Errors.All(e => e.Contains("Matricule Fiscal", StringComparison.OrdinalIgnoreCase))
            ? "invoice.invalid_matricule_fiscal"
            : "invoice.validation_failed";

        var errorDict = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var err in ex.Errors)
        {
            var key = err.Contains("Tenant Matricule Fiscal", StringComparison.OrdinalIgnoreCase)
                ? "matriculeFiscal"
                : err.Contains("Supplier Matricule Fiscal", StringComparison.OrdinalIgnoreCase)
                    ? "supplierMatriculeFiscal"
                    : err.Contains("Customer Matricule Fiscal", StringComparison.OrdinalIgnoreCase)
                        ? "customer.matriculeFiscal"
                        : "invoice";

            if (errorDict.TryGetValue(key, out var existing))
            {
                errorDict[key] = [.. existing, err];
            }
            else
            {
                errorDict[key] = [err];
            }
        }

        return new MappedProblem(
            StatusCodes.Status422UnprocessableEntity,
            "https://tools.ietf.org/html/rfc4918#section-11.2",
            "Unprocessable Entity",
            ex.Message,
            code,
            errorDict);
    }
}
