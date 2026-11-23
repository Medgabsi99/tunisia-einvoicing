namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Effective-dated VAT rate data model.
/// [ASSUMPTION A02]: VAT rates are modelled as temporal data, never hardcoded constants in business logic.
/// </summary>
internal sealed record VatRate(
    decimal Rate,
    DateOnly EffectiveFrom,
    DateOnly? EffectiveTo = null)
{
    public bool IsEffectiveOn(DateOnly date) =>
        date >= EffectiveFrom && (EffectiveTo is null || date <= EffectiveTo.Value);
}
