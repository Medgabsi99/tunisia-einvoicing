namespace TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Public contract for calculating line-level and aggregate taxes for transactions.
/// Uses only plain primitive types; does not depend on Invoicing or infrastructure models.
/// </summary>
public interface ITaxCalculator
{
    TaxCalculationResult Calculate(TaxCalculationRequest request);
}
