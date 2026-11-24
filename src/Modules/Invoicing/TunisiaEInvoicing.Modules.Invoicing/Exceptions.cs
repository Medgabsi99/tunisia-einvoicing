namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Thrown when an illegal state transition is attempted on an invoice aggregate.
/// </summary>
internal sealed class InvalidInvoiceStateTransitionException : Exception
{
    public InvoiceStatus CurrentStatus { get; }
    public string AttemptedTransition { get; }

    public InvalidInvoiceStateTransitionException(InvoiceStatus currentStatus, string attemptedTransition)
        : base($"Cannot transition from state '{currentStatus}' via '{attemptedTransition}'.")
    {
        CurrentStatus = currentStatus;
        AttemptedTransition = attemptedTransition;
    }
}

/// <summary>
/// Thrown when invoice issuance fails legal validation requirements (Code TVA art. 18 § II).
/// Collects and reports all missing or invalid mentions simultaneously.
/// </summary>
internal sealed class InvoiceValidationException : Exception
{
    public IReadOnlyList<string> MissingMentions { get; }

    public InvoiceValidationException(IReadOnlyList<string> missingMentions)
        : base($"Invoice issuance validation failed with {missingMentions.Count} missing or invalid mention(s): {string.Join("; ", missingMentions)}")
    {
        MissingMentions = missingMentions;
    }
}

/// <summary>
/// Thrown when credit note business rules are violated.
/// </summary>
internal sealed class CreditNoteValidationException : Exception
{
    public CreditNoteValidationException(string message) : base(message)
    {
    }
}
