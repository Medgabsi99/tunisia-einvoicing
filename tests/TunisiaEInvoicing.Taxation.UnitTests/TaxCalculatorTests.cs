namespace TunisiaEInvoicing.Taxation.UnitTests;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class TaxCalculatorTests
{
    [Fact]
    public void Calculate_PerLineRounding_DiffersFromBankersRounding()
    {
        // Demonstrates difference between AwayFromZero (half-up, required by A01) and ToEven (banker's).
        // Line calculation: 1 unit * 0.350 TND net * 0.07 (7% VAT) = 0.0245 TND.
        // MidpointRounding.ToEven (banker's): rounds 0.0245 to 0.024 (nearest even 3rd decimal).
        // MidpointRounding.AwayFromZero (half-up): rounds 0.0245 to 0.025.
        var provider = new SampleTaxConfigurationProvider();
        var roundingPolicy = new HalfUpRoundingPolicy();
        var calculator = new TaxCalculator(provider, provider, roundingPolicy);

        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 0.350m, VatRate: 0.07m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var result = calculator.Calculate(request);

        // Hand-computed expected constants
        const decimal expectedLineVat = 0.025m;
        const decimal bankersRoundingValue = 0.024m;

        Assert.Equal(expectedLineVat, result.LineResults[0].VatAmount);
        Assert.NotEqual(bankersRoundingValue, result.LineResults[0].VatAmount);
    }

    [Fact]
    public void Calculate_TotalsAndFiscalStamp_ComputesCorrectPayable()
    {
        // Hand-computed scenario:
        // Line 1: 2 * 10.000 = 20.000 Net, 19% VAT = 3.800 VAT
        // Line 2: 3 * 5.000 = 15.000 Net, 7% VAT = 1.050 VAT
        // Fiscal stamp: 1.000 TND [ASSUMPTION A02]
        // TotalExclTax: 20.000 + 15.000 = 35.000 TND
        // TotalVat: 3.800 + 1.050 = 4.850 TND
        // TotalPayable: 35.000 + 4.850 + 1.000 = 40.850 TND
        var provider = new SampleTaxConfigurationProvider();
        var roundingPolicy = new HalfUpRoundingPolicy();
        var calculator = new TaxCalculator(provider, provider, roundingPolicy);

        var request = new TaxCalculationRequest(
            Lines:
            [
                new TaxCalculationLine(Quantity: 2m, UnitPriceExclTax: 10.000m, VatRate: 0.19m),
                new TaxCalculationLine(Quantity: 3m, UnitPriceExclTax: 5.000m, VatRate: 0.07m)
            ],
            TransactionDate: new DateOnly(2026, 1, 15));

        var result = calculator.Calculate(request);

        // Verification against strictly hand-computed constants
        Assert.Equal(2, result.LineResults.Count);
        Assert.Equal(20.000m, result.LineResults[0].NetAmount);
        Assert.Equal(3.800m, result.LineResults[0].VatAmount);
        Assert.Equal(15.000m, result.LineResults[1].NetAmount);
        Assert.Equal(1.050m, result.LineResults[1].VatAmount);

        Assert.Equal(35.000m, result.TotalExclTax);
        Assert.Equal(4.850m, result.TotalVat);
        Assert.Equal(1.000m, result.FiscalStamp);
        Assert.Equal(40.850m, result.TotalPayable);
    }

    [Fact]
    public void Calculate_GroupingByVatRate_GroupsTaxableAndVatAmounts()
    {
        // 3 lines across 2 rates (0.19 and 0.07):
        // Line 1: 0.19, Net 10.000, VAT 1.900
        // Line 2: 0.07, Net 10.000, VAT 0.700
        // Line 3: 0.19, Net 20.000, VAT 3.800
        // Expected summaries:
        // Rate 0.07: Taxable 10.000, VAT 0.700
        // Rate 0.19: Taxable 30.000, VAT 5.700
        var provider = new SampleTaxConfigurationProvider();
        var roundingPolicy = new HalfUpRoundingPolicy();
        var calculator = new TaxCalculator(provider, provider, roundingPolicy);

        var request = new TaxCalculationRequest(
            Lines:
            [
                new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 10.000m, VatRate: 0.19m),
                new TaxCalculationLine(Quantity: 2m, UnitPriceExclTax: 5.000m, VatRate: 0.07m),
                new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 20.000m, VatRate: 0.19m)
            ],
            TransactionDate: new DateOnly(2026, 2, 1));

        var result = calculator.Calculate(request);

        Assert.Equal(2, result.VatSummaries.Count);

        var summary7 = result.VatSummaries.Single(s => s.VatRate == 0.07m);
        Assert.Equal(10.000m, summary7.TaxableAmount);
        Assert.Equal(0.700m, summary7.VatAmount);

        var summary19 = result.VatSummaries.Single(s => s.VatRate == 0.19m);
        Assert.Equal(30.000m, summary19.TaxableAmount);
        Assert.Equal(5.700m, summary19.VatAmount);
    }

    [Fact]
    public void Calculate_NoEffectiveFiscalStamp_SetsFiscalStampToZero()
    {
        // Provider configured with NO effective fiscal stamp for the given transaction date
        var rateProvider = new SampleTaxConfigurationProvider();
        var emptyStampProvider = new TestFiscalStampProvider(null);
        var calculator = new TaxCalculator(rateProvider, emptyStampProvider, new HalfUpRoundingPolicy());

        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 10.000m, VatRate: 0.19m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var result = calculator.Calculate(request);

        Assert.Equal(0.000m, result.FiscalStamp);
        Assert.Equal(11.900m, result.TotalPayable); // 10.000 Net + 1.900 VAT + 0.000 Stamp
    }

    [Fact]
    public void FiscalStamp_EffectiveBoundaries_ResolvesCorrectly()
    {
        var stamp = new FiscalStamp(1.000m, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31));
        var stampProvider = new TestFiscalStampProvider(stamp);
        var rateProvider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(rateProvider, stampProvider, new HalfUpRoundingPolicy());

        var line = new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 10.000m, VatRate: 0.19m);

        // Before start boundary: 2025-12-31 should yield stamp 0.000
        var resBefore = calculator.Calculate(new TaxCalculationRequest([line], new DateOnly(2025, 12, 31)));
        Assert.Equal(0.000m, resBefore.FiscalStamp);

        // Exact start boundary: 2026-01-01 should yield stamp 1.000
        var resStart = calculator.Calculate(new TaxCalculationRequest([line], new DateOnly(2026, 1, 1)));
        Assert.Equal(1.000m, resStart.FiscalStamp);

        // Exact end boundary: 2026-12-31 should yield stamp 1.000
        var resEnd = calculator.Calculate(new TaxCalculationRequest([line], new DateOnly(2026, 12, 31)));
        Assert.Equal(1.000m, resEnd.FiscalStamp);

        // After end boundary: 2027-01-01 should yield stamp 0.000
        var resAfter = calculator.Calculate(new TaxCalculationRequest([line], new DateOnly(2027, 1, 1)));
        Assert.Equal(0.000m, resAfter.FiscalStamp);
    }

    [Fact]
    public void RateLookup_EffectiveFromBoundary_ReturnsExpectedResult()
    {
        var testRates = new TestTaxRateProvider(
        [
            new VatRate(0.19m, new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31))
        ]);
        var stampProvider = new TestFiscalStampProvider(new FiscalStamp(1.000m, new DateOnly(2020, 1, 1), null));
        var calculator = new TaxCalculator(testRates, stampProvider, new HalfUpRoundingPolicy());

        var singleLine = new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 100.000m, VatRate: 0.19m);

        // Before start boundary: 2025-12-31 should fail
        var reqBefore = new TaxCalculationRequest([singleLine], new DateOnly(2025, 12, 31));
        var exBefore = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(reqBefore));
        Assert.Contains("not effective", exBefore.Message, StringComparison.OrdinalIgnoreCase);

        // Exact start boundary: 2026-01-01 should succeed
        var reqStart = new TaxCalculationRequest([singleLine], new DateOnly(2026, 1, 1));
        var resStart = calculator.Calculate(reqStart);
        Assert.Equal(19.000m, resStart.TotalVat);

        // Exact end boundary: 2026-12-31 should succeed
        var reqEnd = new TaxCalculationRequest([singleLine], new DateOnly(2026, 12, 31));
        var resEnd = calculator.Calculate(reqEnd);
        Assert.Equal(19.000m, resEnd.TotalVat);

        // After end boundary: 2027-01-01 should fail
        var reqAfter = new TaxCalculationRequest([singleLine], new DateOnly(2027, 1, 1));
        var exAfter = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(reqAfter));
        Assert.Contains("not effective", exAfter.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RateLookup_UnknownRate_ThrowsTaxCalculationException()
    {
        var provider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        // 25% (0.25) is not configured
        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 50.000m, VatRate: 0.25m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var exception = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("unknown or not effective", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Calculate_NegativeQuantity_ThrowsTaxCalculationException()
    {
        var provider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: -2m, UnitPriceExclTax: 10.000m, VatRate: 0.19m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var exception = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("Quantity must be greater than zero", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Calculate_ZeroQuantity_ThrowsTaxCalculationException()
    {
        var provider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: 0m, UnitPriceExclTax: 10.000m, VatRate: 0.19m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var exception = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("Quantity must be greater than zero", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Calculate_NegativeUnitPrice_ThrowsTaxCalculationException()
    {
        var provider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        var request = new TaxCalculationRequest(
            Lines: [new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: -10.000m, VatRate: 0.19m)],
            TransactionDate: new DateOnly(2026, 1, 1));

        var exception = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("cannot be negative", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Calculate_EmptyLines_ThrowsTaxCalculationException()
    {
        var provider = new SampleTaxConfigurationProvider();
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        var request = new TaxCalculationRequest(
            Lines: [],
            TransactionDate: new DateOnly(2026, 1, 1));

        var exception = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("at least one line", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddTaxationModule_ResolvesCalculatorAndValidatorViaDependencyInjection()
    {
        var services = new ServiceCollection();
        services.AddTaxationModule();
        using var provider = services.BuildServiceProvider();

        var calculator = provider.GetService<ITaxCalculator>();
        var validator = provider.GetService<IMatriculeFiscalValidator>();

        Assert.NotNull(calculator);
        Assert.NotNull(validator);
    }

    private sealed class TestTaxRateProvider : IVatRateProvider
    {
        private readonly IReadOnlyCollection<VatRate> _rates;

        public TestTaxRateProvider(IReadOnlyCollection<VatRate> rates) => _rates = rates;

        public IReadOnlyCollection<VatRate> GetRates() => _rates;

        public bool TryGetEffectiveRate(decimal rate, DateOnly date, out VatRate? effectiveRate)
        {
            effectiveRate = _rates.FirstOrDefault(r => r.Rate == rate && r.IsEffectiveOn(date));
            return effectiveRate is not null;
        }
    }

    private sealed class TestFiscalStampProvider : IFiscalStampProvider
    {
        private readonly FiscalStamp? _stamp;

        public TestFiscalStampProvider(FiscalStamp? stamp) => _stamp = stamp;

        public FiscalStamp? GetEffectiveStamp(DateOnly date) =>
            _stamp is not null && _stamp.IsEffectiveOn(date) ? _stamp : null;
    }
}
