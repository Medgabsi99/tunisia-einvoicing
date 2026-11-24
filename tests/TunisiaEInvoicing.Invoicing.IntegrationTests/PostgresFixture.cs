namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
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

        // 1. Run Invoicing initial migration
        var options = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;

        var dummyUow = new UnitOfWork(ConnectionString);
        await using var context = new InvoicingDbContext(options, new DevTenantContext(), dummyUow);
        await context.Database.MigrateAsync();
        await dummyUow.DisposeAsync();

        // 2. Create audit test schema and table for dual DbContext transaction integration tests
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE SCHEMA IF NOT EXISTS audit;
            CREATE TABLE IF NOT EXISTS audit.audit_logs (
                id uuid PRIMARY KEY,
                tenant_id uuid NOT NULL,
                action text NOT NULL,
                created_at timestamptz NOT NULL
            );
            """;
        await cmd.ExecuteNonQueryAsync();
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

    internal TestAuditDbContext CreateAuditContext(IUnitOfWork unitOfWork)
    {
        _ = ConnectionString;
        var options = new DbContextOptionsBuilder<TestAuditDbContext>()
            .UseNpgsql(unitOfWork.Connection)
            .Options;

        return new TestAuditDbContext(options, unitOfWork);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresDatabaseTestDefinition : ICollectionFixture<PostgresFixture>
{
    public const string Name = "PostgresDatabaseCollection";
}
