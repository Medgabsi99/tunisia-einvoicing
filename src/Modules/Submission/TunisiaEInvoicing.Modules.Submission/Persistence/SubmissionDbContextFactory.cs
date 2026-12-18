namespace TunisiaEInvoicing.Modules.Submission.Persistence;

using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class SubmissionDbContextFactory : IDesignTimeDbContextFactory<SubmissionDbContext>
{
    public SubmissionDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__Migrations")
            ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? "Host=localhost;Database=tunisia_einvoicing;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<SubmissionDbContext>();
        optionsBuilder.UseNpgsql(
            connectionString,
            n => n.MigrationsHistoryTable("__EFMigrationsHistory", "submission"));

        return new SubmissionDbContext(
            optionsBuilder.Options,
            new DevTenantContext(),
            new UnitOfWork(connectionString));
    }
}
