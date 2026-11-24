namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using Microsoft.EntityFrameworkCore;

/// <summary>
/// Allow-listed administrative query handler authorized to query across tenant boundaries.
/// Strictly restricted and verified by Architecture Rule 5.
/// </summary>
internal sealed class AdministrativeInvoiceQueryHandler
{
    private readonly InvoicingDbContext _dbContext;

    public AdministrativeInvoiceQueryHandler(InvoicingDbContext dbContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    }

    public async Task<IReadOnlyList<Invoice>> GetAllInvoicesUnfilteredAsync(CancellationToken cancellationToken = default)
    {
        return await _dbContext.Invoices
            .IgnoreQueryFilters()
            .ToListAsync(cancellationToken);
    }
}
