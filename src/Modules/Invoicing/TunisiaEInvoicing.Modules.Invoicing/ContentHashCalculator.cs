namespace TunisiaEInvoicing.Modules.Invoicing;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Computes SHA-256 content hash over canonical business serialization of an invoice.
/// [ASSUMPTION A12]: Fixed canonical format with V1 version prefix, LF delimiters, invariant culture,
/// length-prefixed text fields ({length}:{value}) to eliminate delimiter ambiguity, and amounts
/// formatted with 3 decimal places (0.000).
/// Sealed business content excludes lifecycle state, signed bytes, and TTN metadata (ADR 0003).
/// </summary>
internal static class ContentHashCalculator
{
    public const string FormatVersion = "V1";
    public const string FormatVersionWithSupplierIdentity = "V2";

    public static string GetFormatVersion(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return invoice.SupplierLegalName is not null || invoice.SupplierAddress is not null
            ? FormatVersionWithSupplierIdentity
            : FormatVersion;
    }

    public static string SerializeCanonicalString(Invoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        var formatVersion = GetFormatVersion(invoice);
        var includeSupplierDetails = string.Equals(formatVersion, FormatVersionWithSupplierIdentity, StringComparison.Ordinal);

        var sb = new StringBuilder();
        sb.Append(formatVersion).Append('\n');
        AppendLengthPrefixed(sb, invoice.TenantId.Value.ToString("D"));
        AppendLengthPrefixed(sb, invoice.Number?.Value);
        AppendLengthPrefixed(sb, invoice.Kind.ToString());
        AppendLengthPrefixed(sb, invoice.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        AppendLengthPrefixed(sb, invoice.SupplierMatriculeFiscal);
        if (includeSupplierDetails)
        {
            AppendLengthPrefixed(sb, invoice.SupplierLegalName);
            AppendLengthPrefixed(sb, invoice.SupplierAddress);
        }

        AppendLengthPrefixed(sb, invoice.Customer?.Name);
        AppendLengthPrefixed(sb, invoice.Customer?.Address);
        AppendLengthPrefixed(sb, invoice.Customer?.MatriculeFiscal);
        AppendLengthPrefixed(sb, invoice.OriginalInvoiceNumber?.Value);

        // Commercial line items
        sb.Append(invoice.Lines.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            var lineResult = invoice.Totals?.LineResults.ElementAtOrDefault(i);

            AppendLengthPrefixed(sb, line.Description);
            sb.Append(line.Quantity.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(line.UnitPriceExclTax.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(line.VatRate.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append((lineResult?.NetAmount ?? 0m).ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append((lineResult?.VatAmount ?? 0m).ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
        }

        // VAT rate summaries sorted deterministically by VAT rate
        var summaries = invoice.Totals?.VatSummaries ?? [];
        sb.Append(summaries.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        foreach (var summary in summaries.OrderBy(s => s.VatRate))
        {
            sb.Append(summary.VatRate.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(summary.TaxableAmount.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(summary.VatAmount.ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
        }

        // Grand totals
        var totals = invoice.Totals;
        sb.Append((totals?.TotalExclTax ?? 0m).ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append((totals?.TotalVat ?? 0m).ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append((totals?.FiscalStamp ?? 0m).ToString("0.000", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append((totals?.TotalPayable ?? 0m).ToString("0.000", CultureInfo.InvariantCulture));

        return sb.ToString();
    }

    public static string ComputeHash(Invoice invoice)
    {
        var canonicalString = SerializeCanonicalString(invoice);
        var utf8Bytes = Encoding.UTF8.GetBytes(canonicalString);
        var hashBytes = SHA256.HashData(utf8Bytes);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static void AppendLengthPrefixed(StringBuilder sb, string? value)
    {
        var str = value ?? string.Empty;
        sb.Append(str.Length.ToString(CultureInfo.InvariantCulture))
          .Append(':')
          .Append(str)
          .Append('\n');
    }
}
