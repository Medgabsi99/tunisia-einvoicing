namespace TunisiaEInvoicing.Modules.Taxation;

using TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Internal domain implementation of ITaxCalculator.
/// Computes line amounts, per-rate VAT groupings, fiscal stamp, and total payable in TND.
/// Scope limits: no discounts, no withholding tax, no foreign currency, because none are in the baseline.
/// </summary>
internal sealed class TaxCalculator : ITaxCalculator
{
    private readonly IVatRateProvider _vatRateProvider;
    private readonly IFiscalStampProvider _fiscalStampProvider;
    private readonly IRoundingPolicy _roundingPolicy;

    public TaxCalculator(
        IVatRateProvider vatRateProvider,
        IFiscalStampProvider fiscalStampProvider,
        IRoundingPolicy roundingPolicy)
    {
        _vatRateProvider = vatRateProvider;
        _fiscalStampProvider = fiscalStampProvider;
        _roundingPolicy = roundingPolicy;
    }

    public TaxCalculationResult Calculate(TaxCalculationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Lines is null || request.Lines.Count == 0)
        {
            throw new TaxCalculationException("Tax calculation request must contain at least one line.");
        }

        var lineResults = new List<TaxLineResult>(request.Lines.Count);

        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line.Quantity <= 0m)
            {
                throw new TaxCalculationException(
                    $"Line {i + 1}: Quantity must be greater than zero, found {line.Quantity}.");
            }

            if (line.UnitPriceExclTax < 0m)
            {
                throw new TaxCalculationException(
                    $"Line {i + 1}: Unit price excluding tax cannot be negative, found {line.UnitPriceExclTax}.");
            }

            if (!_vatRateProvider.TryGetEffectiveRate(line.VatRate, request.TransactionDate, out _))
            {
                throw new TaxCalculationException(
                    $"Line {i + 1}: VAT rate {line.VatRate} is unknown or not effective on {request.TransactionDate:yyyy-MM-dd}.");
            }

            // [ASSUMPTION A11: line-level rounding pending TEIF spec]
            var unroundedNet = line.Quantity * line.UnitPriceExclTax;
            var netAmount = _roundingPolicy.RoundMoney(unroundedNet);

            var unroundedVat = netAmount * line.VatRate;
            var vatAmount = _roundingPolicy.RoundTax(unroundedVat);

            lineResults.Add(new TaxLineResult(netAmount, line.VatRate, vatAmount));
        }

        // Group taxable amounts and VAT by VAT rate
        var vatSummaries = lineResults
            .GroupBy(l => l.VatRate)
            .OrderBy(g => g.Key)
            .Select(g => new VatRateSummary(
                VatRate: g.Key,
                TaxableAmount: g.Sum(l => l.NetAmount),
                VatAmount: g.Sum(l => l.VatAmount)))
            .ToList();

        var totalExclTax = lineResults.Sum(l => l.NetAmount);
        var totalVat = lineResults.Sum(l => l.VatAmount);

        // Fiscal stamp [REPORTED in TEIF totals; rule is OPEN; ASSUMPTION A02 configured data, not subject to VAT]
        var stamp = _fiscalStampProvider.GetEffectiveStamp(request.TransactionDate);
        var fiscalStampAmount = stamp is not null ? _roundingPolicy.RoundMoney(stamp.Amount) : 0.000m;

        var totalPayable = totalExclTax + totalVat + fiscalStampAmount;

        return new TaxCalculationResult(
            LineResults: lineResults,
            VatSummaries: vatSummaries,
            TotalExclTax: totalExclTax,
            TotalVat: totalVat,
            FiscalStamp: fiscalStampAmount,
            TotalPayable: totalPayable);
    }
}
