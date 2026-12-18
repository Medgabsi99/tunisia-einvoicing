namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class InvoicingDbContextFactory : IDesignTimeDbContextFactory<InvoicingDbContext>
{
    public InvoicingDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Migrations")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? "Host=localhost;Database=tunisia_einvoicing;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<InvoicingDbContext>();
        optionsBuilder.UseNpgsql(connectionString);

        return new InvoicingDbContext(
            optionsBuilder.Options,
            new DevTenantContext(),
            new UnitOfWork(connectionString));
    }
}
