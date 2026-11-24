namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Represents a single commercial line item on an invoice.
/// [SOURCED: Code TVA art. 18 § II: designation, unit price excl. tax, and VAT rate].
/// [ASSUMPTION A18]: Line quantity and unit price excluding tax have a maximum scale of 3 decimal places (millime precision).
/// </summary>
internal sealed class InvoiceLine
{
    public Guid Id { get; }
    public string Description { get; }
    public decimal Quantity { get; }
    public decimal UnitPriceExclTax { get; }
    public decimal VatRate { get; }

#pragma warning disable CS8618
    private InvoiceLine() { }
#pragma warning restore CS8618

    public InvoiceLine(
        Guid id,
        string description,
        decimal quantity,
        decimal unitPriceExclTax,
        decimal vatRate)
    {
        if (decimal.Round(quantity, 3) != quantity)
        {
            throw new ArgumentException("Quantity cannot have more than 3 decimal places [ASSUMPTION A18].", nameof(quantity));
        }

        if (decimal.Round(unitPriceExclTax, 3) != unitPriceExclTax)
        {
            throw new ArgumentException("Unit price excluding tax cannot have more than 3 decimal places [ASSUMPTION A18].", nameof(unitPriceExclTax));
        }

        Id = id == Guid.Empty ? Guid.NewGuid() : id;
        Description = description;
        Quantity = quantity;
        UnitPriceExclTax = unitPriceExclTax;
        VatRate = vatRate;
    }
}
