namespace TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Strongly typed identifier scoping an entity to a specific tenant (company/legal entity).
/// [ASSUMPTION A08]: Multi-tenancy isolation key shared across all modules.
/// </summary>
public readonly record struct TenantId(Guid Value)
{
    public static TenantId New() => new(Guid.NewGuid());
    public static TenantId Empty => new(Guid.Empty);

    public override string ToString() => Value.ToString();

    public static implicit operator Guid(TenantId id) => id.Value;
    public static implicit operator TenantId(Guid value) => new(value);
}
