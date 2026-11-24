namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using TunisiaEInvoicing.Infrastructure.Shared;

internal interface INumberSequenceAllocator
{
    Task<int> AllocateNextAsync(TenantId tenantId, string series, int fiscalYear, CancellationToken cancellationToken = default);
}
