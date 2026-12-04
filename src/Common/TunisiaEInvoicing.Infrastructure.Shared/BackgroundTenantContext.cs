namespace TunisiaEInvoicing.Infrastructure.Shared;

using System;

/// <summary>
/// Scoped tenant holder for background worker execution when no <c>HttpContext</c> is present.
/// Ignored unconditionally by <see cref="ClaimsTenantContext"/> whenever an <c>HttpContext</c> exists.
/// </summary>
public sealed class BackgroundTenantContext
{
    public TenantId? TenantId { get; private set; }

    public void SetTenant(TenantId tenantId)
    {
        if (tenantId.Value == Guid.Empty)
        {
            throw new ArgumentException("Tenant ID must be non-empty.", nameof(tenantId));
        }

        TenantId = tenantId;
    }

    public void Clear() => TenantId = null;
}
