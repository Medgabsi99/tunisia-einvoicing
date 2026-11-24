namespace TunisiaEInvoicing.Infrastructure.Shared;

public interface ITenantContext
{
    TenantId CurrentTenantId { get; }
}
