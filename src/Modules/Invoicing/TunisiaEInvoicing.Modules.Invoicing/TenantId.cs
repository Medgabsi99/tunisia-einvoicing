namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Strongly typed identifier scoping an entity to a specific tenant (company/legal entity).
/// [ASSUMPTION A08]: Multi-tenancy isolation key.
/// </summary>
internal readonly record struct TenantId(Guid Value)
{
    public static TenantId New() => new(Guid.NewGuid());
    public override string ToString() => Value.ToString();
}
