namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class InvoicingMigrationRunner : IDbMigrationRunner
{
    private readonly InvoicingDbContext _dbContext;

    public InvoicingMigrationRunner(InvoicingDbContext dbContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await _dbContext.Database.MigrateAsync(cancellationToken);
    }
}
