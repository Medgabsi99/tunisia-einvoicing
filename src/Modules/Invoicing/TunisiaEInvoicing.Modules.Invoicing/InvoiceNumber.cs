namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Value object representing an uninterrupted sequential invoice number.
/// Format: {SERIES}-{YYYY}-{NNNNNN} (e.g. FAC-2026-000001).
/// [SOURCED: Code TVA art. 18 § III.1: uninterrupted series ("série ininterrompue")].
/// [ASSUMPTION A03]: Format and per-tenant, per-year sequence structure.
/// </summary>
internal sealed class InvoiceNumber : IEquatable<InvoiceNumber>, IComparable<InvoiceNumber>
{
    public string Value { get; }
    public string SeriesCode { get; }
    public int FiscalYear { get; }
    public long SequenceNumber { get; }

    public InvoiceNumber(string seriesCode, int fiscalYear, long sequenceNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(seriesCode);
        if (fiscalYear < 2000 || fiscalYear > 2999)
        {
            throw new ArgumentOutOfRangeException(nameof(fiscalYear), "Fiscal year must be a 4-digit year between 2000 and 2999.");
        }

        if (sequenceNumber <= 0 || sequenceNumber > 999999)
        {
            throw new ArgumentOutOfRangeException(nameof(sequenceNumber), "Sequence number must be between 1 and 999,999.");
        }

        SeriesCode = seriesCode.Trim().ToUpperInvariant();
        FiscalYear = fiscalYear;
        SequenceNumber = sequenceNumber;
        Value = $"{SeriesCode}-{FiscalYear:D4}-{SequenceNumber:D6}";
    }

    public static InvoiceNumber Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var parts = value.Trim().Split('-');
        if (parts.Length != 3 ||
            !int.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var year) ||
            !long.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var seq))
        {
            throw new FormatException($"Invalid invoice number format '{value}'. Expected {{SERIES}}-{{YYYY}}-{{NNNNNN}}.");
        }

        return new InvoiceNumber(parts[0], year, seq);
    }

    public override string ToString() => Value;

    public bool Equals(InvoiceNumber? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return string.Equals(Value, other.Value, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) =>
        Equals(obj as InvoiceNumber);

    public override int GetHashCode() =>
        StringComparer.Ordinal.GetHashCode(Value);

    public int CompareTo(InvoiceNumber? other)
    {
        if (other is null)
        {
            return 1;
        }

        var yearComp = FiscalYear.CompareTo(other.FiscalYear);
        if (yearComp != 0)
        {
            return yearComp;
        }

        var seriesComp = string.Compare(SeriesCode, other.SeriesCode, StringComparison.Ordinal);
        if (seriesComp != 0)
        {
            return seriesComp;
        }

        return SequenceNumber.CompareTo(other.SequenceNumber);
    }

    public static bool operator ==(InvoiceNumber? left, InvoiceNumber? right) =>
        Equals(left, right);

    public static bool operator !=(InvoiceNumber? left, InvoiceNumber? right) =>
        !Equals(left, right);
}
