namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Modules.Taxation;

internal sealed class DbTaxConfigurationProvider : IVatRateProvider, IFiscalStampProvider
{
    private readonly TaxationDbContext _dbContext;
    private static readonly object Lock = new();
    private static IReadOnlyList<VatRate>? _cachedVatRates;
    private static IReadOnlyList<FiscalStamp>? _cachedFiscalStamps;

    public DbTaxConfigurationProvider(TaxationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public static void InvalidateCache()
    {
        lock (Lock)
        {
            _cachedVatRates = null;
            _cachedFiscalStamps = null;
        }
    }

    private IReadOnlyList<VatRate> EnsureVatRatesLoaded()
    {
        lock (Lock)
        {
            if (_cachedVatRates is not null)
            {
                return _cachedVatRates;
            }

            var entities = _dbContext.VatRates.AsNoTracking().ToList();
            _cachedVatRates = entities
                .Select(e => new VatRate(e.Rate, e.EffectiveFrom, e.EffectiveTo))
                .ToList();

            return _cachedVatRates;
        }
    }

    private IReadOnlyList<FiscalStamp> EnsureFiscalStampsLoaded()
    {
        lock (Lock)
        {
            if (_cachedFiscalStamps is not null)
            {
                return _cachedFiscalStamps;
            }

            var entities = _dbContext.FiscalStamps.AsNoTracking().ToList();
            _cachedFiscalStamps = entities
                .Select(e => new FiscalStamp(e.Amount, e.EffectiveFrom, e.EffectiveTo))
                .ToList();

            return _cachedFiscalStamps;
        }
    }

    public IReadOnlyCollection<VatRate> GetRates()
    {
        return EnsureVatRatesLoaded();
    }

    public bool TryGetEffectiveRate(decimal rate, DateOnly date, out VatRate? effectiveRate)
    {
        var rates = EnsureVatRatesLoaded();
        effectiveRate = rates.FirstOrDefault(r => r.Rate == rate && r.IsEffectiveOn(date));
        return effectiveRate is not null;
    }

    public FiscalStamp? GetEffectiveStamp(DateOnly date)
    {
        var stamps = EnsureFiscalStampsLoaded();
        return stamps.FirstOrDefault(s => s.IsEffectiveOn(date));
    }
}
