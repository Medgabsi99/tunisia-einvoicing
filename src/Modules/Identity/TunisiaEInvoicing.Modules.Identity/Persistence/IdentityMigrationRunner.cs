namespace TunisiaEInvoicing.Modules.Identity.Persistence;

using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class IdentityMigrationRunner : IDbMigrationRunner
{
    private readonly IdentityDbContext _context;

    public IdentityMigrationRunner(IdentityDbContext context)
    {
        _context = context;
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await _context.Database.MigrateAsync(cancellationToken);
    }
}
