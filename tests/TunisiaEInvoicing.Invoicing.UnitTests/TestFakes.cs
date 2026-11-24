namespace TunisiaEInvoicing.Invoicing.UnitTests;

using TunisiaEInvoicing.Modules.Taxation.Contracts;

internal sealed class FakeTaxCalculator : ITaxCalculator
{
    public TaxCalculationResult Calculate(TaxCalculationRequest request)
    {
        var lineResults = request.Lines.Select(l =>
        {
            var net = decimal.Round(l.Quantity * l.UnitPriceExclTax, 3, MidpointRounding.AwayFromZero);
            var vat = decimal.Round(net * l.VatRate, 3, MidpointRounding.AwayFromZero);
            return new TaxLineResult(net, l.VatRate, vat);
        }).ToList();

        var vatSummaries = lineResults
            .GroupBy(l => l.VatRate)
            .OrderBy(g => g.Key)
            .Select(g => new VatRateSummary(g.Key, g.Sum(l => l.NetAmount), g.Sum(l => l.VatAmount)))
            .ToList();

        var totalNet = lineResults.Sum(l => l.NetAmount);
        var totalVat = lineResults.Sum(l => l.VatAmount);
        const decimal stamp = 1.000m;
        var totalPayable = totalNet + totalVat + stamp;

        return new TaxCalculationResult(lineResults, vatSummaries, totalNet, totalVat, stamp, totalPayable);
    }
}

internal sealed class FakeMatriculeValidator : IMatriculeFiscalValidator
{
    public bool ShouldFail { get; set; }

    public MatriculeFiscalValidationResult Validate(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new MatriculeFiscalValidationResult(false, null, "Matricule Fiscal cannot be null or empty.");
        }

        if (ShouldFail || input.Contains("INVALID", StringComparison.OrdinalIgnoreCase))
        {
            return new MatriculeFiscalValidationResult(false, null, "Invalid Matricule Fiscal structure or check letter.");
        }

        return new MatriculeFiscalValidationResult(true, input.Trim().ToUpperInvariant(), null);
    }
}
