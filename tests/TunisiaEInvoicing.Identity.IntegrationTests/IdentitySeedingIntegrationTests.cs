namespace TunisiaEInvoicing.Identity.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using TunisiaEInvoicing.Modules.Identity.Services;
using Xunit;

[Collection(IdentityPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class IdentitySeedingIntegrationTests
{
    private readonly PostgresFixture _fixture;

    public IdentitySeedingIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class MockHostEnv(string env) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public async Task SeedAsync_WhenConditionsMet_SeedsExactlyThreeUsers_AndIsIdempotent()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        // Clean out any dev users before test
        await using (var cleanCtx = new IdentityDbContext(options))
        {
            cleanCtx.Users.RemoveRange(cleanCtx.Users.Where(u => u.TenantId == DevTenantContext.DefaultTenantId));
            await cleanCtx.SaveChangesAsync();
        }

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SEED_DEV_USERS"] = "true",
            ["DEV_SEED_PASSWORD"] = "DevAdminP@ss123!"
        }).Build();

        var env = new MockHostEnv(Environments.Development);
        var hasher = new PasswordHasher<User>();

        // 1. First run: seeds 3 users
        await using (var db = new IdentityDbContext(options))
        {
            var seeder = new IdentitySeedService(db, hasher, env, config, NullLogger<IdentitySeedService>.Instance);
            await seeder.SeedAsync();
        }

        await using (var verifyCtx = new IdentityDbContext(options))
        {
            var count = await verifyCtx.Users.CountAsync(u => u.TenantId == DevTenantContext.DefaultTenantId);
            Assert.Equal(3, count);
        }

        // 2. Second run: idempotent, no duplicate key errors, exactly 3 users remain
        await using (var db = new IdentityDbContext(options))
        {
            var seeder = new IdentitySeedService(db, hasher, env, config, NullLogger<IdentitySeedService>.Instance);
            await seeder.SeedAsync();
        }

        await using (var verifyCtx2 = new IdentityDbContext(options))
        {
            var count = await verifyCtx2.Users.CountAsync(u => u.TenantId == DevTenantContext.DefaultTenantId);
            Assert.Equal(3, count);
        }
    }

    [Fact]
    public async Task SeedAsync_WhenNotDevelopment_DoesNotSeed()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SEED_DEV_USERS"] = "true",
            ["DEV_SEED_PASSWORD"] = "DevAdminP@ss123!"
        }).Build();

        var env = new MockHostEnv(Environments.Staging); // Staging environment
        var hasher = new PasswordHasher<User>();

        int countBefore;
        await using (var db = new IdentityDbContext(options))
        {
            countBefore = await db.Users.CountAsync();
            var seeder = new IdentitySeedService(db, hasher, env, config, NullLogger<IdentitySeedService>.Instance);
            await seeder.SeedAsync();
        }

        await using (var db = new IdentityDbContext(options))
        {
            var countAfter = await db.Users.CountAsync();
            Assert.Equal(countBefore, countAfter);
        }
    }

    [Fact]
    public async Task SeedAsync_WhenSeedDevUsersNotTrue_DoesNotSeed()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SEED_DEV_USERS"] = "false",
            ["DEV_SEED_PASSWORD"] = "DevAdminP@ss123!"
        }).Build();

        var env = new MockHostEnv(Environments.Development);
        var hasher = new PasswordHasher<User>();

        int countBefore;
        await using (var db = new IdentityDbContext(options))
        {
            countBefore = await db.Users.CountAsync();
            var seeder = new IdentitySeedService(db, hasher, env, config, NullLogger<IdentitySeedService>.Instance);
            await seeder.SeedAsync();
        }

        await using (var db = new IdentityDbContext(options))
        {
            var countAfter = await db.Users.CountAsync();
            Assert.Equal(countBefore, countAfter);
        }
    }

    [Fact]
    public async Task SeedAsync_WhenPasswordMissing_DoesNotSeed()
    {
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"))
            .Options;

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SEED_DEV_USERS"] = "true",
            ["DEV_SEED_PASSWORD"] = "" // Missing password
        }).Build();

        var env = new MockHostEnv(Environments.Development);
        var hasher = new PasswordHasher<User>();

        int countBefore;
        await using (var db = new IdentityDbContext(options))
        {
            countBefore = await db.Users.CountAsync();
            var seeder = new IdentitySeedService(db, hasher, env, config, NullLogger<IdentitySeedService>.Instance);
            await seeder.SeedAsync();
        }

        await using (var db = new IdentityDbContext(options))
        {
            var countAfter = await db.Users.CountAsync();
            Assert.Equal(countBefore, countAfter);
        }
    }
}
