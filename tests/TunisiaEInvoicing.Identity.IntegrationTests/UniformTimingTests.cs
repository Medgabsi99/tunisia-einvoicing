namespace TunisiaEInvoicing.Identity.IntegrationTests;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Identity;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using Xunit;

[Collection(IdentityPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class UniformTimingTests
{
    private readonly PostgresFixture _fixture;

    public UniformTimingTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class CountingPasswordHasher : IPasswordHasher<User>
    {
        private readonly PasswordHasher<User> _inner = new();
        public int CallCount { get; private set; }

        public string HashPassword(User user, string password) => _inner.HashPassword(user, password);

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            CallCount++;
            return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; } = now;
    }

    private sealed class TestHostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "UniformTimingTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private sealed class SimpleTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    [Fact]
    public async Task LoginAsync_UniformTiming_CallsHasherExactlyOncePerPath()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FixedClock(now);
        var tenantId = TenantId.New();
        var countingHasher = new CountingPasswordHasher();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IHostEnvironment>(new TestHostEnv());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));

        services.AddIdentityModule();
        services.AddAuditModule();

        // Register counting fake as the active hasher (replaces default Scoped registration)
        services.AddScoped<IPasswordHasher<User>>(_ => countingHasher);

        var sp = services.BuildServiceProvider();

        const string realPassword = "StrongUserPassword#1";
        var passwordHash = countingHasher.HashPassword(null!, realPassword);

        // Seed 3 users: inactive, locked, active
        var inactiveEmail = $"inactive_{Guid.NewGuid():N}@test.tn";
        var lockedEmail = $"locked_{Guid.NewGuid():N}@test.tn";
        var activeEmail = $"active_{Guid.NewGuid():N}@test.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();

            var inactiveUser = new User(Guid.NewGuid(), tenantId, inactiveEmail, passwordHash, UserRole.Accountant, now, isActive: false);
            var lockedUser = new User(Guid.NewGuid(), tenantId, lockedEmail, passwordHash, UserRole.Auditor, now, isActive: true);
            // Lock out user until now + 15 mins
            lockedUser.RecordFailedLogin(now, maxAttempts: 1, lockoutDuration: TimeSpan.FromMinutes(15));

            var activeUser = new User(Guid.NewGuid(), tenantId, activeEmail, passwordHash, UserRole.Admin, now, isActive: true);

            db.Users.AddRange(inactiveUser, lockedUser, activeUser);
            await db.SaveChangesAsync();
        }

        // Path 1: Unknown User
        using (var scope = sp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var beforeCount = countingHasher.CallCount;
            var result = await auth.LoginAsync(new LoginCommand($"unknown_{Guid.NewGuid():N}@test.tn", "AnyPassword#123"));

            Assert.False(result.IsSuccess);
            Assert.Equal("Invalid email or password.", result.Error);
            Assert.Equal(beforeCount + 1, countingHasher.CallCount); // Exactly 1 hash verification (dummy)
        }

        // Path 2: Inactive User
        using (var scope = sp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var beforeCount = countingHasher.CallCount;
            var result = await auth.LoginAsync(new LoginCommand(inactiveEmail, "AnyPassword#123"));

            Assert.False(result.IsSuccess);
            Assert.Equal("Invalid email or password.", result.Error);
            Assert.Equal(beforeCount + 1, countingHasher.CallCount); // Exactly 1 hash verification (dummy)
        }

        // Path 3: Locked User
        using (var scope = sp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var beforeCount = countingHasher.CallCount;
            var result = await auth.LoginAsync(new LoginCommand(lockedEmail, "AnyPassword#123"));

            Assert.False(result.IsSuccess);
            Assert.Equal("Invalid email or password.", result.Error);
            Assert.Equal(beforeCount + 1, countingHasher.CallCount); // Exactly 1 hash verification (dummy)
        }

        // Path 4: Wrong Password for active, unlocked user
        using (var scope = sp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var beforeCount = countingHasher.CallCount;
            var result = await auth.LoginAsync(new LoginCommand(activeEmail, "WrongPassword#999"));

            Assert.False(result.IsSuccess);
            Assert.Equal("Invalid email or password.", result.Error);
            Assert.Equal(beforeCount + 1, countingHasher.CallCount); // Exactly 1 hash verification (real hash check)
        }
    }
}
