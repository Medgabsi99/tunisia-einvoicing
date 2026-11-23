namespace TunisiaEInvoicing.Modules.Taxation;

internal interface IVatRateProvider
{
    IReadOnlyCollection<VatRate> GetRates();
    bool TryGetEffectiveRate(decimal rate, DateOnly date, out VatRate? effectiveRate);
}

internal interface IFiscalStampProvider
{
    FiscalStamp? GetEffectiveStamp(DateOnly date);
}
