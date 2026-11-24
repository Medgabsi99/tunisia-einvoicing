namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

internal sealed class FiscalStampEntity
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}
