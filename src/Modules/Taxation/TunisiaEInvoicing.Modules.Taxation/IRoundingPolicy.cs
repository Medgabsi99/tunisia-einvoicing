namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Strategy for rounding currency amounts and tax calculations in Tunisian Dinars (TND).
/// [ASSUMPTION A01]: TND uses 3 decimal places (millimes), rounded half-up (MidpointRounding.AwayFromZero).
/// [ASSUMPTION A11]: The rounding point is applied per line (rounding line net amount and line VAT amount),
/// pending official TEIF specification clarity on line vs group vs invoice level rounding.
/// </summary>
internal interface IRoundingPolicy
{
    decimal RoundMoney(decimal amount);
    decimal RoundTax(decimal amount);
}
