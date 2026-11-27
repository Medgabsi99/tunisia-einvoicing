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
