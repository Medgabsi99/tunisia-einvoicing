namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Submission.Persistence;
using TunisiaEInvoicing.Modules.Taxation.Persistence;
using Xunit;

public sealed class ApiPostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("tunisia_einvoicing_api_e2e_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly string _runtimePassword = $"Rt_{Guid.NewGuid():N}!";

    public string ConnectionString => _container.GetConnectionString();
    public string AdminConnectionString => _container.GetConnectionString();
    public const string RuntimeRoleName = DatabaseRuntimeRoleProvisioner.DefaultRuntimeRoleName;
    internal string RuntimePassword => _runtimePassword;
    public string RuntimeConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        var invoicingOptions = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;
        await using (var uow1 = new UnitOfWork(ConnectionString))
        await using (var ctx = new InvoicingDbContext(invoicingOptions, new DevTenantContext(), uow1))
        {
            await ctx.Database.MigrateAsync();
        }

        var taxationOptions = new DbContextOptionsBuilder<TaxationDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"))
            .Options;
        await using (var uow2 = new UnitOfWork(ConnectionString))
        await using (var ctx = new TaxationDbContext(taxationOptions, uow2))
        {
            await ctx.Database.MigrateAsync();
        }

        var auditOptions = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;
        await using (var uow3 = new UnitOfWork(ConnectionString))
        await using (var ctx = new AuditDbContext(auditOptions, uow3))
        {
            await ctx.Database.MigrateAsync();
        }

        var identityOptions = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;
        await using (var uow4 = new UnitOfWork(ConnectionString))
        await using (var ctx = new IdentityDbContext(identityOptions, uow4, new DevTenantContext()))
        {
            await ctx.Database.MigrateAsync();
        }

        var submissionOptions = new DbContextOptionsBuilder<SubmissionDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "submission"))
            .Options;
        await using (var uow5 = new UnitOfWork(ConnectionString))
        await using (var ctx = new SubmissionDbContext(submissionOptions, new DevTenantContext(), uow5))
        {
            await ctx.Database.MigrateAsync();
        }

        await DatabaseRuntimeRoleProvisioner.ApplyAsync(
            AdminConnectionString,
            RuntimeRoleName,
            _runtimePassword,
            requireAllModuleSchemas: true);

        RuntimeConnectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Username = RuntimeRoleName,
            Password = _runtimePassword
        }.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        await _container.DisposeAsync();
    }

    internal IdentityDbContext CreateIdentityContext(ITenantContext? tenantContext = null)
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;
        return new IdentityDbContext(options, unitOfWork: null, tenantContext);
    }

    internal InvoicingDbContext CreateInvoicingContext(ITenantContext tenantContext)
    {
        var options = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;
        return new InvoicingDbContext(options, tenantContext);
    }

    internal AuditDbContext CreateAuditContext()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;
        return new AuditDbContext(options);
    }

    internal WebApplicationFactory<Program> CreateApiFactory(Action<IWebHostBuilder>? configureBuilder = null)
    {
        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Runtime", RuntimeConnectionString);
            builder.UseSetting("APPLY_MIGRATIONS", "false");
            builder.UseSetting("SEED_DEV_USERS", "false");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "false");
            builder.UseSetting("Submission:Worker:Enabled", "false");
            configureBuilder?.Invoke(builder);
        });
    }
}

[CollectionDefinition(Name)]
public sealed class ApiPostgresDatabaseTestDefinition : ICollectionFixture<ApiPostgresFixture>
{
    public const string Name = "ApiPostgresDatabaseCollection";
}
