namespace TunisiaEInvoicing.Infrastructure.Shared;

public interface IDbMigrationRunner
{
    Task MigrateAsync(CancellationToken cancellationToken = default);
}
