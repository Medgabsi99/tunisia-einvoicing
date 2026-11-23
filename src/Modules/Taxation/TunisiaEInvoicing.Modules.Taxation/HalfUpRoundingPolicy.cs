namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Standard rounding policy for Tunisian Dinars (TND): 3 decimal places (millimes), MidpointRounding.AwayFromZero.
/// [ASSUMPTION A01]: Currency and rounding rule.
/// [ASSUMPTION A11]: Line-level rounding point.
/// </summary>
internal sealed class HalfUpRoundingPolicy : IRoundingPolicy
{
    public const int CurrencyDecimals = 3;

    public decimal RoundMoney(decimal amount) =>
        decimal.Round(amount, CurrencyDecimals, MidpointRounding.AwayFromZero);

    public decimal RoundTax(decimal amount) =>
        decimal.Round(amount, CurrencyDecimals, MidpointRounding.AwayFromZero);
}
