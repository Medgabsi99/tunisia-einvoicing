namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Exception thrown when tax calculation inputs violate domain invariants.
/// </summary>
internal sealed class TaxCalculationException : Exception
{
    public TaxCalculationException(string message) : base(message)
    {
    }
}
