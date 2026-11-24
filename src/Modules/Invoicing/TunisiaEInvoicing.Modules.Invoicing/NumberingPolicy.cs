namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Policy governing numbering series prefixes and conventions.
/// [ASSUMPTION A13]: Series code "FAC" for standard invoices and "AV" for credit notes.
/// [ASSUMPTION A14]: Series counters reset per fiscal year.
/// [OPEN question 9]: Whether credit notes legally share the invoice series or require a distinct series.
/// </summary>
internal static class NumberingPolicy
{
    public const string InvoiceSeries = "FAC";
    public const string CreditNoteSeries = "AV";

    public static string GetSeriesCode(DocumentKind kind) =>
        kind == DocumentKind.CreditNote ? CreditNoteSeries : InvoiceSeries;
}
