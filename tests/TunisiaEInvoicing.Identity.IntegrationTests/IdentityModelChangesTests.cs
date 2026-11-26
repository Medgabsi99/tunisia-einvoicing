namespace TunisiaEInvoicing.Identity.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using Xunit;

[Collection(IdentityPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class IdentityModelChangesTests
{
    private readonly PostgresFixture _fixture;

    public IdentityModelChangesTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void IdentityDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        using var context = new IdentityDbContext(options);
        Assert.False(context.Database.HasPendingModelChanges());
    }
}
