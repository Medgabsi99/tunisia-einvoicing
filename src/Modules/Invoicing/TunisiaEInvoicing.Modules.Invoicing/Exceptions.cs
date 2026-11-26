namespace TunisiaEInvoicing.Modules.Invoicing;

using TunisiaEInvoicing.Modules.Invoicing.Contracts;

/// <summary>
/// Thrown when an illegal state transition is attempted on an invoice aggregate.
/// </summary>
internal sealed class InvalidInvoiceStateTransitionException : InvoiceStateConflictException
{
    public new InvoiceStatus CurrentStatus { get; }

    public InvalidInvoiceStateTransitionException(InvoiceStatus currentStatus, string attemptedTransition)
        : base(
            currentStatus.ToString(),
            attemptedTransition,
            $"Cannot transition from state '{currentStatus}' via '{attemptedTransition}'.")
    {
        CurrentStatus = currentStatus;
    }
}

/// <summary>
/// Thrown when invoice issuance fails legal validation requirements (Code TVA art. 18 § II).
/// Collects and reports all missing or invalid mentions simultaneously.
/// </summary>
internal sealed class InvoiceValidationException : InvoiceDomainValidationException
{
    public IReadOnlyList<string> MissingMentions { get; }

    public InvoiceValidationException(IReadOnlyList<string> missingMentions)
        : base(
            missingMentions,
            $"Invoice issuance validation failed with {missingMentions.Count} missing or invalid mention(s): {string.Join("; ", missingMentions)}")
    {
        MissingMentions = missingMentions;
    }
}

/// <summary>
/// Thrown when credit note business rules are violated.
/// </summary>
internal sealed class CreditNoteValidationException : CreditNoteDomainValidationException
{
    public CreditNoteValidationException(string message) : base(message)
    {
    }
}
