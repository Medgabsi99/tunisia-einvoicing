namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

internal sealed class NumberSequenceEntity
{
    public Guid TenantId { get; set; }
    public string Series { get; set; } = string.Empty;
    public int FiscalYear { get; set; }
    public int LastValue { get; set; }
}
