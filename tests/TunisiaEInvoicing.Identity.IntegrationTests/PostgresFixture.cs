namespace TunisiaEInvoicing.Identity.IntegrationTests;

using System;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using Xunit;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("tunisia_einvoicing_identity_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        // 1. Run Identity migrations
        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        var dummyUow1 = new UnitOfWork(ConnectionString);
        await using var identityContext = new IdentityDbContext(identityOptions, dummyUow1, new DevTenantContext());
        await identityContext.Database.MigrateAsync();
        await dummyUow1.DisposeAsync();

        // 2. Run Audit migrations
        var auditOptions = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;

        var dummyUow2 = new UnitOfWork(ConnectionString);
        await using var auditContext = new AuditDbContext(auditOptions, dummyUow2);
        await auditContext.Database.MigrateAsync();
        await dummyUow2.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    internal IdentityDbContext CreateIdentityContext(ITenantContext? tenantContext = null, IUnitOfWork? unitOfWork = null)
    {
        var optionsBuilder = new DbContextOptionsBuilder<IdentityDbContext>();
        if (unitOfWork is not null)
        {
            optionsBuilder.UseNpgsql(unitOfWork.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"));
        }
        else
        {
            optionsBuilder.UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"));
        }

        return new IdentityDbContext(optionsBuilder.Options, unitOfWork, tenantContext ?? new DevTenantContext());
    }

    internal AuditDbContext CreateAuditContext(IUnitOfWork? unitOfWork = null)
    {
        var optionsBuilder = new DbContextOptionsBuilder<AuditDbContext>();
        if (unitOfWork is not null)
        {
            optionsBuilder.UseNpgsql(unitOfWork.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"));
        }
        else
        {
            optionsBuilder.UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"));
        }

        return new AuditDbContext(optionsBuilder.Options, unitOfWork);
    }
}

[CollectionDefinition(Name)]
public sealed class IdentityPostgresDatabaseTestDefinition : ICollectionFixture<PostgresFixture>
{
    public const string Name = "IdentityPostgresDatabaseCollection";
}
