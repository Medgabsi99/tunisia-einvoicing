namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation.Persistence;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class ModelChangesTests
{
    private readonly PostgresFixture _fixture;

    public ModelChangesTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void InvoicingDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing"))
            .Options;

        using var context = new InvoicingDbContext(options, new DevTenantContext());
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public void TaxationDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<TaxationDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"))
            .Options;

        using var context = new TaxationDbContext(options);
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public void AuditDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;

        using var context = new AuditDbContext(options);
        Assert.False(context.Database.HasPendingModelChanges());
    }
}
