namespace TunisiaEInvoicing.Modules.Documents;

using System;
using System.Globalization;

internal static class TunisianNumberFormatter
{
    public const string CurrencyCode = "TND";

    public static string FormatDecimal(decimal value)
        => value.ToString("0.000", CultureInfo.InvariantCulture);

    public static string FormatMoney(decimal amount)
        => $"{FormatDecimal(amount)} {CurrencyCode}";

    public static string FormatVatRate(decimal vatRate)
        => $"{(vatRate * 100m).ToString("0.##", CultureInfo.InvariantCulture)} %";

    public static string FormatDate(DateOnly date)
        => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static string FormatTimestamp(DateTimeOffset? value)
        => value is null
            ? "—"
            : value.Value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
}
