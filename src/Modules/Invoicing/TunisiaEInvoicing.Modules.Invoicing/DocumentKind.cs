namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Identifies whether the document is a standard commercial invoice or a corrective credit note.
/// [ASSUMPTION A04]: Corrections use a linked credit note (avoir).
/// </summary>
internal enum DocumentKind
{
    Invoice = 1,
    CreditNote = 2
}
