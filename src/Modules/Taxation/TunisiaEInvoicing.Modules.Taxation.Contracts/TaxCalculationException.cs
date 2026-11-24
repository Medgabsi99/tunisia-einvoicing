namespace TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Exception thrown when tax calculation inputs violate domain invariants.
/// Public contract exception so calling modules can handle tax calculation errors.
/// </summary>
public sealed class TaxCalculationException : Exception
{
    public TaxCalculationException(string message) : base(message)
    {
    }
}
