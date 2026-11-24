namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Pure domain concept representing a sequence counter for numbering invoices and credit notes.
/// Format: {SERIES}-{YYYY}-{NNNNNN}.
/// [SOURCED: Code TVA art. 18 § III.1: uninterrupted series].
/// [ASSUMPTION A03 / A14]: Illustrates sequential allocation with yearly reset.
/// Note: The absolute gapless guarantee against concurrent transactions requires database row-level locking
/// (SELECT ... FOR UPDATE on tenant counter row per ADR 0001) implemented in Phase 3.
/// In-memory counter alone cannot guarantee gaplessness under concurrent transactions.
/// </summary>
internal sealed class NumberSequence
{
    public TenantId TenantId { get; }
    public int FiscalYear { get; }
    public string SeriesCode { get; }
    public long LastValue { get; private set; }

    public NumberSequence(TenantId tenantId, int fiscalYear, string seriesCode, long initialValue = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesCode);
        if (fiscalYear < 2000 || fiscalYear > 2999)
        {
            throw new ArgumentOutOfRangeException(nameof(fiscalYear), "Fiscal year must be between 2000 and 2999.");
        }

        if (initialValue < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialValue), "Initial counter value cannot be negative.");
        }

        TenantId = tenantId;
        FiscalYear = fiscalYear;
        SeriesCode = seriesCode.Trim().ToUpperInvariant();
        LastValue = initialValue;
    }

    public InvoiceNumber Allocate()
    {
        var nextValue = checked(LastValue + 1);
        var number = new InvoiceNumber(SeriesCode, FiscalYear, nextValue);
        LastValue = nextValue;
        return number;
    }
}
