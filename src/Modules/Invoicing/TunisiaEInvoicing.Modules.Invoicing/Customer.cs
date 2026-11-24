namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Customer legal identification and billing address.
/// [SOURCED: Code TVA art. 18 § II: customer identification and address are mandatory; tax ID is mandatory
/// only where the customer must declare its existence to tax administration, thus optional here].
/// </summary>
internal sealed record Customer(
    string Name,
    string Address,
    string? MatriculeFiscal = null)
{
    private Customer() : this(string.Empty, string.Empty, null) { }
}
