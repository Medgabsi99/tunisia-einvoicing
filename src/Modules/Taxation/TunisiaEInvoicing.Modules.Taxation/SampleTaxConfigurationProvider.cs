namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// In-memory provider of sample VAT rates and fiscal stamp for development and demonstration.
/// Note: Development seed data only; tenant-configurable effective-dated data backed by persistence comes in Phase 3.
/// [ASSUMPTION A02: no supplied source states these; 7%, 13%, 19% VAT rates and 1.000 TND stamp are common reported values].
/// Scope limits: no discounts, no withholding tax, no foreign currency, because none are in the baseline.
/// </summary>
internal sealed class SampleTaxConfigurationProvider : IVatRateProvider, IFiscalStampProvider
{
    // [ASSUMPTION A02]: Sample seed rates with indefinite validity starting 2020-01-01
    private static readonly VatRate[] SeedVatRates =
    [
        new(0.07m, new DateOnly(2020, 1, 1), null),
        new(0.13m, new DateOnly(2020, 1, 1), null),
        new(0.19m, new DateOnly(2020, 1, 1), null)
    ];

    // [ASSUMPTION A02]: Sample fiscal stamp of 1.000 TND effective from 2020-01-01
    private static readonly FiscalStamp SeedFiscalStamp =
        new(1.000m, new DateOnly(2020, 1, 1), null);

    public IReadOnlyCollection<VatRate> GetRates() => SeedVatRates;

    public bool TryGetEffectiveRate(decimal rate, DateOnly date, out VatRate? effectiveRate)
    {
        effectiveRate = SeedVatRates.FirstOrDefault(r => r.Rate == rate && r.IsEffectiveOn(date));
        return effectiveRate is not null;
    }

    public FiscalStamp? GetEffectiveStamp(DateOnly date)
    {
        return SeedFiscalStamp.IsEffectiveOn(date) ? SeedFiscalStamp : null;
    }
}
