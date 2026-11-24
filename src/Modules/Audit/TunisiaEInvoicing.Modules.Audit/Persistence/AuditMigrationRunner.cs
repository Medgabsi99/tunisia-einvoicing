namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class AuditMigrationRunner : IDbMigrationRunner
{
    private readonly AuditDbContext _context;

    public AuditMigrationRunner(AuditDbContext context)
    {
        _context = context;
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await _context.Database.MigrateAsync(cancellationToken);
    }
}
