namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Effective-dated fiscal stamp (droit de timbre) data model.
/// [REPORTED]: TEIF totals include the fiscal stamp; the rule itself is [OPEN].
/// [ASSUMPTION A02]: Modelled as configurable data with effective dates, added to total payable and not subject to VAT.
/// </summary>
internal sealed record FiscalStamp(
    decimal Amount,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo = null)
{
    public bool IsEffectiveOn(DateOnly date) =>
        date >= EffectiveFrom && (EffectiveTo is null || date <= EffectiveTo.Value);
}
