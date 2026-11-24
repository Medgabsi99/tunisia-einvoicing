namespace TunisiaEInvoicing.Modules.Invoicing;

using TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Financial and tax breakdown totals calculated via ITaxCalculator contract.
/// </summary>
internal sealed record InvoiceTotals(
    IReadOnlyList<TaxLineResult> LineResults,
    IReadOnlyList<VatRateSummary> VatSummaries,
    decimal TotalExclTax,
    decimal TotalVat,
    decimal FiscalStamp,
    decimal TotalPayable)
{
    private InvoiceTotals() : this([], [], 0m, 0m, 0m, 0m) { }
}
