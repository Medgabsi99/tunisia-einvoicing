namespace TunisiaEInvoicing.Invoicing.UnitTests;

using TunisiaEInvoicing.Modules.Invoicing;
using Xunit;

public sealed class NumberingTests
{
    [Fact]
    public void Allocate_ConsecutiveNumbers_IncrementsSequenceWithoutGaps()
    {
        var tenantId = TenantId.New();
        var sequence = new NumberSequence(tenantId, 2026, "FAC");

        var num1 = sequence.Allocate();
        var num2 = sequence.Allocate();
        var num3 = sequence.Allocate();

        Assert.Equal("FAC-2026-000001", num1.Value);
        Assert.Equal("FAC-2026-000002", num2.Value);
        Assert.Equal("FAC-2026-000003", num3.Value);
        Assert.Equal(1, num1.SequenceNumber);
        Assert.Equal(2, num2.SequenceNumber);
        Assert.Equal(3, num3.SequenceNumber);
    }

    [Fact]
    public void Allocate_NewFiscalYear_RestartsSequenceAtOne()
    {
        var tenantId = TenantId.New();

        var seq2026 = new NumberSequence(tenantId, 2026, "FAC", initialValue: 500);
        var last2026 = seq2026.Allocate();
        Assert.Equal("FAC-2026-000501", last2026.Value);

        // New fiscal year 2027 resets counter to 1 [ASSUMPTION A14]
        var seq2027 = new NumberSequence(tenantId, 2027, "FAC", initialValue: 0);
        var first2027 = seq2027.Allocate();
        Assert.Equal("FAC-2027-000001", first2027.Value);
    }

    [Fact]
    public void Allocate_SequenceExceedsLimit_DoesNotMutateLastValue()
    {
        // InvoiceNumber sequence number is capped at 999999 (6 digits: NNNNNN)
        // If building InvoiceNumber throws, LastValue must remain 999999 and not increment
        var tenantId = TenantId.New();
        var sequence = new NumberSequence(tenantId, 2026, "FAC", initialValue: 999999);

        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => sequence.Allocate());
        Assert.Contains("Sequence number must be between 1 and 999,999", ex.Message);
        Assert.Equal(999999, sequence.LastValue);
    }

    [Fact]
    public void NumberingPolicy_SeriesCodes_DistinguishesInvoiceAndCreditNote()
    {
        Assert.Equal("FAC", NumberingPolicy.GetSeriesCode(DocumentKind.Invoice));
        Assert.Equal("AV", NumberingPolicy.GetSeriesCode(DocumentKind.CreditNote));
    }

    [Fact]
    public void InvoiceNumber_Parse_ValidAndInvalidFormats()
    {
        var parsed = InvoiceNumber.Parse("FAC-2026-000123");
        Assert.Equal("FAC", parsed.SeriesCode);
        Assert.Equal(2026, parsed.FiscalYear);
        Assert.Equal(123, parsed.SequenceNumber);

        Assert.Throws<FormatException>(() => InvoiceNumber.Parse("INVALID-FORMAT"));
        Assert.Throws<FormatException>(() => InvoiceNumber.Parse("FAC-YEAR-000001"));
        Assert.Throws<ArgumentException>(() => InvoiceNumber.Parse(""));
    }
}
