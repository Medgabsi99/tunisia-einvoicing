namespace TunisiaEInvoicing.Modules.Submission.Persistence;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class SubmissionMigrationRunner : IDbMigrationRunner
{
    private readonly SubmissionDbContext _dbContext;

    public SubmissionMigrationRunner(SubmissionDbContext dbContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
    }

    public Task MigrateAsync(CancellationToken cancellationToken = default)
        => _dbContext.Database.MigrateAsync(cancellationToken);
}
