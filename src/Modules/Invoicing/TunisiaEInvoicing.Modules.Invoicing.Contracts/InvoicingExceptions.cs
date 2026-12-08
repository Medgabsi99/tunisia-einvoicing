namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Collections.Generic;

public class InvoiceDomainValidationException : Exception
{
    public IReadOnlyList<string> Errors { get; }

    public InvoiceDomainValidationException(IReadOnlyList<string> errors, string message)
        : base(message)
    {
        Errors = errors ?? [];
    }
}

public class CreditNoteDomainValidationException : Exception
{
    public CreditNoteDomainValidationException(string message)
        : base(message)
    {
    }
}

public class InvoiceStateConflictException : Exception
{
    public string CurrentStatus { get; }
    public string AttemptedTransition { get; }

    public InvoiceStateConflictException(string currentStatus, string attemptedTransition, string message)
        : base(message)
    {
        CurrentStatus = currentStatus;
        AttemptedTransition = attemptedTransition;
    }
}

public sealed class NumberSequenceOverflowException : Exception
{
    public string SeriesCode { get; }
    public int FiscalYear { get; }
    public int AttemptedSequence { get; }

    public NumberSequenceOverflowException(
        string seriesCode,
        int fiscalYear,
        int attemptedSequence,
        string message)
        : base(message)
    {
        SeriesCode = seriesCode;
        FiscalYear = fiscalYear;
        AttemptedSequence = attemptedSequence;
    }
}

public sealed class DraftConcurrencyException : Exception
{
    public DraftConcurrencyException(string message)
        : base(message)
    {
    }
}

public sealed class TenantSupplierProfileMissingException : Exception
{
    public TenantSupplierProfileMissingException()
        : base("Tenant supplier profile must be configured before creating or replacing an invoice draft.")
    {
    }
}

public sealed class TenantMatriculeLockedException : Exception
{
    public TenantMatriculeLockedException()
        : base("Tenant Matricule Fiscal cannot be changed after at least one document has been issued.")
    {
    }
}

public sealed class TenantProfilePreconditionRequiredException : Exception
{
    public TenantProfilePreconditionRequiredException()
        : base("The If-Match header is required when updating an existing tenant supplier profile.")
    {
    }
}

public sealed class InvoiceIssueDateInFutureException : Exception
{
    public DateOnly IssueDate { get; }
    public DateOnly MaxAllowedDate { get; }

    public InvoiceIssueDateInFutureException(DateOnly issueDate, DateOnly maxAllowedDate)
        : base($"Issue date '{issueDate:yyyy-MM-dd}' cannot be later than '{maxAllowedDate:yyyy-MM-dd}'.")
    {
        IssueDate = issueDate;
        MaxAllowedDate = maxAllowedDate;
    }
}

public sealed class IdempotencyKeyMismatchException : Exception
{
    public IdempotencyKeyMismatchException()
        : base("The Idempotency-Key was already used with a different request payload or route.")
    {
    }
}

public sealed class IdempotencyInProgressException : Exception
{
    public IdempotencyInProgressException()
        : base("A request with the same Idempotency-Key is currently in progress. Retry shortly.")
    {
    }
}

public sealed class TenantProfileConflictException : Exception
{
    public TenantProfileConflictException()
        : base("A tenant supplier profile was concurrently created for this tenant.")
    {
    }
}

public sealed class InvoiceNotFoundException : Exception
{
    public const string ErrorCode = "invoice.not_found";

    public string Code { get; } = ErrorCode;

    public InvoiceNotFoundException()
        : base("Invoice was not found.")
    {
    }
}

public sealed class InvoiceNotIssuedException : Exception
{
    public const string ErrorCode = "invoice.not_issued";

    public string CurrentStatus { get; }
    public string Code { get; } = ErrorCode;

    public InvoiceNotIssuedException(string currentStatus)
        : base($"Operation cannot be performed because the invoice is in '{currentStatus}' state rather than 'Issued'.")
    {
        CurrentStatus = currentStatus;
    }
}

public sealed class InvoiceNotSignedException : Exception
{
    public const string ErrorCode = "invoice.not_signed";

    public string CurrentStatus { get; }
    public string Code { get; } = ErrorCode;

    public InvoiceNotSignedException(string currentStatus)
        : base($"Signed document is not available because the invoice is in '{currentStatus}' state and has not been signed.")
    {
        CurrentStatus = currentStatus;
    }
}

/// <summary>
/// Generic signing failure without internal XML, path, or key details (stable code: signing.failed).
/// Note: <c>SigningKeyUnavailableException</c> (code <c>signing.key_unavailable</c>) is defined in
/// <c>TunisiaEInvoicing.Modules.Compliance.Teif.Contracts</c>.
/// </summary>
public sealed class SigningFailedException : Exception
{
    public const string ErrorCode = "signing.failed";

    public string Code { get; } = ErrorCode;

    public SigningFailedException()
        : base("Invoice signing failed.")
    {
    }
}

public sealed class InvoiceIntegrityException : Exception
{
    public const string ErrorCode = "invoice.integrity_check_failed";

    public string Code { get; } = ErrorCode;

    public InvoiceIntegrityException()
        : base("Invoice business content integrity check failed.")
    {
    }
}

public sealed class InvoiceAlreadySubmittedException : Exception
{
    public string CurrentStatus { get; }

    public InvoiceAlreadySubmittedException(string currentStatus)
        : base($"Invoice has already been submitted and is currently in '{currentStatus}' state.")
    {
        CurrentStatus = currentStatus;
    }
}

public sealed class InvoiceSignerIdentityMissingException : Exception
{
    public InvoiceSignerIdentityMissingException()
        : base("Signed invoice is missing persisted signer certificate identity.")
    {
    }
}

public sealed class InvoiceNotSubmittedException : Exception
{
    public string CurrentStatus { get; }

    public InvoiceNotSubmittedException(string currentStatus)
        : base($"Operation requires 'Submitted' state, but invoice is in '{currentStatus}' state.")
    {
        CurrentStatus = currentStatus;
    }
}

public sealed class InvoiceNotRegisteredException : Exception
{
    public const string ErrorCode = "invoice.not_registered";

    public string CurrentStatus { get; }

    public InvoiceNotRegisteredException(string currentStatus)
        : base($"Registration receipt is unavailable because the invoice is in '{currentStatus}' state.")
    {
        CurrentStatus = currentStatus;
    }
}

public sealed class InvoiceDraftPdfNotAllowedException : Exception
{
    public const string ErrorCode = "invoice.draft_pdf_not_allowed";

    public InvoiceDraftPdfNotAllowedException()
        : base("PDF generation is unavailable while the invoice is in Draft status because no legal invoice number has been allocated.")
    {
    }
}
