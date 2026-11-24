namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation.Persistence;
using Xunit;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("tunisia_einvoicing_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        // 1. Run Invoicing migrations
        var invoicingOptions = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;

        var dummyUow1 = new UnitOfWork(ConnectionString);
        await using var invoicingContext = new InvoicingDbContext(invoicingOptions, new DevTenantContext(), dummyUow1);
        await invoicingContext.Database.MigrateAsync();
        await dummyUow1.DisposeAsync();

        // 2. Run Taxation migrations
        var taxationOptions = new DbContextOptionsBuilder<TaxationDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"))
            .Options;

        var dummyUow2 = new UnitOfWork(ConnectionString);
        await using var taxationContext = new TaxationDbContext(taxationOptions, dummyUow2);
        await taxationContext.Database.MigrateAsync();
        await dummyUow2.DisposeAsync();

        // 3. Run Audit migrations
        var auditOptions = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;

        var dummyUow3 = new UnitOfWork(ConnectionString);
        await using var auditContext = new AuditDbContext(auditOptions, dummyUow3);
        await auditContext.Database.MigrateAsync();
        await dummyUow3.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    internal InvoicingDbContext CreateInvoicingContext(ITenantContext tenantContext, IUnitOfWork unitOfWork)
    {
        _ = ConnectionString;
        var options = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(unitOfWork.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;

        return new InvoicingDbContext(options, tenantContext, unitOfWork);
    }

    internal TaxationDbContext CreateTaxationContext(IUnitOfWork unitOfWork)
    {
        _ = ConnectionString;
        var options = new DbContextOptionsBuilder<TaxationDbContext>()
            .UseNpgsql(unitOfWork.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"))
            .Options;

        return new TaxationDbContext(options, unitOfWork);
    }

    internal AuditDbContext CreateAuditContext(IUnitOfWork unitOfWork)
    {
        _ = ConnectionString;
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(unitOfWork.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;

        return new AuditDbContext(options, unitOfWork);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseTestDefinition : ICollectionFixture<PostgresFixture>
{
    public const string Name = "PostgresDatabaseCollection";
}
