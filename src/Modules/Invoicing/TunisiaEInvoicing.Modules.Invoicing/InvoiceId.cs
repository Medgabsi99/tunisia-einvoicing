namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Strongly typed identifier for an Invoice aggregate root.
/// </summary>
internal readonly record struct InvoiceId(Guid Value)
{
    public static InvoiceId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString();
}
