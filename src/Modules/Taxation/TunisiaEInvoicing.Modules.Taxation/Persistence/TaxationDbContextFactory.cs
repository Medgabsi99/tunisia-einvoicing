namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class TaxationDbContextFactory : IDesignTimeDbContextFactory<TaxationDbContext>
{
    public TaxationDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Migrations")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? "Host=localhost;Database=tunisia_einvoicing;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<TaxationDbContext>();
        optionsBuilder.UseNpgsql(connectionString);

        return new TaxationDbContext(optionsBuilder.Options, new UnitOfWork(connectionString));
    }
}
