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
