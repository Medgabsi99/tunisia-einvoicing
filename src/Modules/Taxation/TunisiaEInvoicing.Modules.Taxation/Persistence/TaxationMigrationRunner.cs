namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class TaxationMigrationRunner : IDbMigrationRunner
{
    private readonly TaxationDbContext _context;

    public TaxationMigrationRunner(TaxationDbContext context)
    {
        _context = context;
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await _context.Database.MigrateAsync(cancellationToken);
    }
}
