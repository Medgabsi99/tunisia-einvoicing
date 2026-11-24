namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Persistence;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class TaxationDatabaseTests
{
    private readonly PostgresFixture _fixture;

    public TaxationDatabaseTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task EffectiveDateSelection_ReturnsCorrectRatesAndStamps()
    {
        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateTaxationContext(uow);
        var provider = new DbTaxConfigurationProvider(context);

        // Date in 2026: Seed rates are effective from 2020-01-01 to infinity
        var found19 = provider.TryGetEffectiveRate(0.19m, new DateOnly(2026, 6, 1), out var rate19);
        Assert.True(found19);
        Assert.NotNull(rate19);
        Assert.Equal(0.19m, rate19.Rate);

        var stamp2026 = provider.GetEffectiveStamp(new DateOnly(2026, 6, 1));
        Assert.NotNull(stamp2026);
        Assert.Equal(1.000m, stamp2026.Amount);

        // Date before 2020: Seed rates are NOT effective before 2020-01-01
        var foundPre2020 = provider.TryGetEffectiveRate(0.19m, new DateOnly(2018, 1, 1), out var ratePre2020);
        Assert.False(foundPre2020);
        Assert.Null(ratePre2020);

        var stampPre2020 = provider.GetEffectiveStamp(new DateOnly(2018, 1, 1));
        Assert.Null(stampPre2020);
    }

    [Fact]
    public async Task OverlappingVatRates_ViolatesExclusionConstraint()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        // Seed data already contains: STANDARD_19 with [2020-01-01, NULL)
        // Inserting an overlapping STANDARD_19 record must violate btree_gist exclusion constraint
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO taxation.vat_rates (id, rate, category, effective_from, effective_to)
VALUES (@id, 0.2100, 'STANDARD_19', '2024-01-01', '2028-01-01');";
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Contains("EXCL_vat_rates_category_period", ex.ConstraintName ?? ex.Message);
    }

    [Fact]
    public async Task UnknownVatRate_ThrowsTaxCalculationException()
    {
        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateTaxationContext(uow);
        var provider = new DbTaxConfigurationProvider(context);
        var calculator = new TaxCalculator(provider, provider, new HalfUpRoundingPolicy());

        var lines = new[]
        {
            new TaxCalculationLine(Quantity: 1m, UnitPriceExclTax: 100m, VatRate: 0.25m) // 25% is unknown
        };

        var request = new TaxCalculationRequest(lines, new DateOnly(2026, 5, 1));

        var ex = Assert.Throws<TaxCalculationException>(() => calculator.Calculate(request));
        Assert.Contains("is unknown or not effective", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CacheInvalidation_RefreshesLoadedEntities()
    {
        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateTaxationContext(uow);
        var provider = new DbTaxConfigurationProvider(context);

        // Initially 0.10m rate does not exist
        Assert.False(provider.TryGetEffectiveRate(0.10m, new DateOnly(2026, 1, 1), out _));

        // Insert new rate for category 'SPECIAL_10'
        context.VatRates.Add(new VatRateEntity
        {
            Id = Guid.NewGuid(),
            Rate = 0.10m,
            Category = "SPECIAL_10",
            EffectiveFrom = new DateOnly(2026, 1, 1),
            EffectiveTo = null
        });
        await context.SaveChangesAsync();

        // Invalidate cache
        DbTaxConfigurationProvider.InvalidateCache();

        // Now provider sees the newly added rate
        Assert.True(provider.TryGetEffectiveRate(0.10m, new DateOnly(2026, 1, 1), out var newRate));
        Assert.NotNull(newRate);
        Assert.Equal(0.10m, newRate.Rate);
    }
}
