namespace TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Development-only tenant context resolving to a deterministic default tenant ID.
/// In production, replaced by claims/header-based tenant context resolution.
/// </summary>
public sealed class DevTenantContext : ITenantContext
{
    public static readonly TenantId DefaultTenantId = new(Guid.Parse("11111111-1111-1111-1111-111111111111"));

    public TenantId CurrentTenantId => DefaultTenantId;
}
