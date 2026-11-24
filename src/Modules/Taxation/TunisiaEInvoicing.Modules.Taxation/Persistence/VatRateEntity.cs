namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

internal sealed class VatRateEntity
{
    public Guid Id { get; set; }
    public decimal Rate { get; set; }
    public string Category { get; set; } = string.Empty;
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}
