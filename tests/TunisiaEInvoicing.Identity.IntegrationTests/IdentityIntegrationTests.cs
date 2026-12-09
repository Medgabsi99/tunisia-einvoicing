namespace TunisiaEInvoicing.Identity.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Identity;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using TunisiaEInvoicing.Modules.Identity.Services;
using Xunit;

[Collection(IdentityPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class IdentityIntegrationTests
{
    private readonly PostgresFixture _fixture;

    public IdentityIntegrationTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class TestClock(DateTimeOffset initial) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = initial;
        public void Advance(TimeSpan duration) => UtcNow = UtcNow.Add(duration);
    }

    private sealed class TestHostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "IdentityIntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private ServiceProvider BuildServiceProvider(TestClock clock, TenantId tenantId)
    {
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IHostEnvironment>(new TestHostEnv());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));

        services.AddIdentityModule();
        services.AddAuditModule();

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task SchemaAndConstraints_RawSql_Verified()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        // 1. Table existence in schema 'identity'
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT to_regclass('identity.users') IS NOT NULL;";
            var exists = (bool)(await cmd.ExecuteScalarAsync())!;
            Assert.True(exists, "Table 'identity.users' must exist in database.");
        }

        // 2. Check constraint 'CK_users_role' exists
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT COUNT(*)
                FROM pg_constraint con
                JOIN pg_class rel ON rel.oid = con.conrelid
                JOIN pg_namespace nsp ON nsp.oid = rel.relnamespace
                WHERE nsp.nspname = 'identity'
                  AND rel.relname = 'users'
                  AND con.conname = 'CK_users_role';";
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(1, count);
        }

        // 3. Unique index 'IX_users_email' exists on email column
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT COUNT(*)
                FROM pg_indexes
                WHERE schemaname = 'identity'
                  AND tablename = 'users'
                  AND indexname = 'IX_users_email';";
            var count = Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(1, count);
        }

        var tenant1 = Guid.NewGuid();
        var tenant2 = Guid.NewGuid();

        // 4. Test Check Constraint: Inserting an invalid role ('InvalidRole') fails with check_violation (23514)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO identity.users (id, tenant_id, email, password_hash, role, failed_attempt_count, lockout_end, created_at, is_active)
                VALUES (@id, @tenant_id, @email, @hash, @role, 0, NULL, NOW(), true);";
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("tenant_id", tenant1);
            cmd.Parameters.AddWithValue("email", $"invalid_role_{Guid.NewGuid():N}@test.tn");
            cmd.Parameters.AddWithValue("hash", "dummy_hash");
            cmd.Parameters.AddWithValue("role", "SuperUser");

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal("23514", ex.SqlState);
        }

        // 5. Test Global Email Uniqueness (Item 1): A second user with the same email in another tenant is rejected by IX_users_email
        var sharedEmail = $"global_unique_{Guid.NewGuid():N}@test.tn";
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                INSERT INTO identity.users (id, tenant_id, email, password_hash, role, failed_attempt_count, lockout_end, created_at, is_active)
                VALUES (@id, @tenant_id, @email, @hash, 'Admin', 0, NULL, NOW(), true);";
            cmd.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd.Parameters.AddWithValue("tenant_id", tenant1);
            cmd.Parameters.AddWithValue("email", sharedEmail);
            cmd.Parameters.AddWithValue("hash", "dummy_hash");
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var cmd2 = conn.CreateCommand())
        {
            cmd2.CommandText = @"
                INSERT INTO identity.users (id, tenant_id, email, password_hash, role, failed_attempt_count, lockout_end, created_at, is_active)
                VALUES (@id, @tenant_id, @email, @hash, 'Accountant', 0, NULL, NOW(), true);";
            cmd2.Parameters.AddWithValue("id", Guid.NewGuid());
            cmd2.Parameters.AddWithValue("tenant_id", tenant2); // Different tenant!
            cmd2.Parameters.AddWithValue("email", sharedEmail);  // Same email
            cmd2.Parameters.AddWithValue("hash", "dummy_hash");

            var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd2.ExecuteNonQueryAsync());
            Assert.Equal("23505", ex.SqlState); // unique_violation: rejected by global unique index
        }
    }

    [Fact]
    public async Task Login_ParallelWrongPasswordAttempts_AllReturn401_AndUserEndsLocked()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var sp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        const string correctPassword = "CorrectPassword#123!";
        var email = $"parallel_test_{Guid.NewGuid():N}@enterprise.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = new User(
                Guid.NewGuid(),
                tenantId,
                email,
                hasher.HashPassword(null!, correctPassword),
                UserRole.Accountant,
                clock.UtcNow,
                isActive: true);

            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        // Fire 20 parallel wrong-password logins for one user
        const int parallelAttempts = 20;
        var tasks = Enumerable.Range(0, parallelAttempts).Select(async _ =>
        {
            using var scope = sp.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            return await auth.LoginAsync(new LoginCommand(email, "WrongPassword#999!"));
        });

        var results = await Task.WhenAll(tasks);

        // All must return the same generic 401 without exceptions
        foreach (var res in results)
        {
            Assert.False(res.IsSuccess);
            Assert.Null(res.AccessToken);
            Assert.Equal("Invalid email or password.", res.Error);
        }

        // Verify user ends locked and failed_attempt_count >= 5
        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Email == email);
            Assert.True(user.FailedAttemptCount >= 5, $"Failed attempt count should be >= 5 but was {user.FailedAttemptCount}");
            Assert.NotNull(user.LockoutEnd);
            Assert.True(user.LockoutEnd.Value > clock.UtcNow);
        }
    }

    [Fact]
    public async Task Login_LockoutAfter5Failures_AndRecoveryAfterLockoutPeriod()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var sp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        const string correctPassword = "CorrectPassword#123!";
        var email = $"lockout_seq_{Guid.NewGuid():N}@enterprise.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = new User(
                Guid.NewGuid(),
                tenantId,
                email,
                hasher.HashPassword(null!, correctPassword),
                UserRole.Admin,
                clock.UtcNow,
                isActive: true);

            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        // 1. Attempt 4 failures: count increments, no lockout
        for (var i = 1; i <= 4; i++)
        {
            using var scope = sp.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var res = await auth.LoginAsync(new LoginCommand(email, "WrongPass#1"));
            Assert.False(res.IsSuccess);

            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Email == email);
            Assert.Equal(i, user.FailedAttemptCount);
            Assert.Null(user.LockoutEnd);
        }

        // 2. 5th failure triggers lockout
        {
            using var scope = sp.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var res = await auth.LoginAsync(new LoginCommand(email, "WrongPass#1"));
            Assert.False(res.IsSuccess);

            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Email == email);
            Assert.Equal(5, user.FailedAttemptCount);
            Assert.NotNull(user.LockoutEnd);
            Assert.True(Math.Abs((user.LockoutEnd.Value - clock.UtcNow.AddMinutes(15)).TotalMilliseconds) < 100);

            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var failedAudits = await auditDb.AuditLogs
                .Where(a => a.TenantId == tenantId.Value && a.EntityId == user.Id.ToString() && a.Action == "UserLoginFailed")
                .ToListAsync();
            Assert.Equal(5, failedAudits.Count);
            Assert.All(failedAudits, audit =>
            {
                Assert.NotNull(audit.Details);
                Assert.Contains(user.Id.ToString(), audit.Details, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(email, audit.Details, StringComparison.OrdinalIgnoreCase);
            });
        }

        // 3. 6th attempt with CORRECT password fails because account is locked out
        {
            using var scope = sp.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var res = await auth.LoginAsync(new LoginCommand(email, correctPassword));
            Assert.False(res.IsSuccess);
            Assert.Equal("Invalid email or password.", res.Error);
        }

        // 4. Advance time past lockout window (16 minutes)
        clock.Advance(TimeSpan.FromMinutes(16));

        // 5. Attempt with correct password succeeds and resets lockout atomically
        {
            using var scope = sp.CreateScope();
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            var res = await auth.LoginAsync(new LoginCommand(email, correctPassword));
            Assert.True(res.IsSuccess);
            Assert.NotNull(res.AccessToken);

            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Email == email);
            Assert.Equal(0, user.FailedAttemptCount);
            Assert.Null(user.LockoutEnd);
        }
    }

    [Fact]
    public async Task Login_SuccessfulLogin_ReturnsValidJwt_AndAuditsSuccess()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var sp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        const string password = "StrongPassword#2026!";
        var email = $"success_{Guid.NewGuid():N}@enterprise.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = new User(
                Guid.NewGuid(),
                tenantId,
                email,
                hasher.HashPassword(null!, password),
                UserRole.Accountant,
                clock.UtcNow,
                isActive: true);

            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        LoginResult result;
        using (var scope = sp.CreateScope())
        {
            var authService = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            result = await authService.LoginAsync(new LoginCommand(email, password));
        }

        Assert.True(result.IsSuccess);
        Assert.NotNull(result.AccessToken);
        Assert.NotNull(result.User);
        Assert.Equal(email, result.User.Email);
        Assert.Equal(UserRole.Accountant, result.User.Role);
        Assert.Equal(tenantId.Value, result.User.TenantId);

        // Validate token claims
        using (var scope = sp.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            Assert.Equal(tokenService.ExpirationSeconds, result.ExpiresIn);

            var tokenValidation = await tokenService.ValidateTokenAsync(result.AccessToken);
            Assert.True(tokenValidation.IsValid);
            Assert.Equal(result.User.Id, tokenValidation.UserId);
            Assert.Equal(tenantId.Value, tokenValidation.TenantId);
            Assert.Equal(email, tokenValidation.Email);
            Assert.Equal("Accountant", tokenValidation.Role);
        }

        // Verify audit log
        using (var scope = sp.CreateScope())
        {
            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var auditLog = await auditDb.AuditLogs
                .FirstOrDefaultAsync(a => a.TenantId == tenantId.Value && a.Action == "UserLoginSuccess");

            Assert.NotNull(auditLog);
            Assert.Equal("User", auditLog.EntityType);
            Assert.Equal(result.User.Id.ToString(), auditLog.EntityId);
            Assert.NotNull(auditLog.Details);
            Assert.Contains(result.User.Id.ToString(), auditLog.Details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(email, auditLog.Details, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Login_UnknownEmailAndWrongPassword_ReturnIdenticalGeneric401Response()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var sp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        const string correctPassword = "CorrectPassword#123!";
        var existingEmail = $"known_{Guid.NewGuid():N}@enterprise.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = new User(
                Guid.NewGuid(),
                tenantId,
                existingEmail,
                hasher.HashPassword(null!, correctPassword),
                UserRole.Auditor,
                clock.UtcNow,
                isActive: true);

            db.Users.Add(user);
            await db.SaveChangesAsync();
        }

        LoginResult wrongPassResult;
        LoginResult unknownEmailResult;

        using (var scope = sp.CreateScope())
        {
            var authService = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            wrongPassResult = await authService.LoginAsync(new LoginCommand(existingEmail, "WrongPassword#999!"));
            unknownEmailResult = await authService.LoginAsync(new LoginCommand($"unknown_{Guid.NewGuid():N}@test.tn", "WrongPassword#999!"));
        }

        Assert.False(wrongPassResult.IsSuccess);
        Assert.False(unknownEmailResult.IsSuccess);
        Assert.Null(wrongPassResult.AccessToken);
        Assert.Null(unknownEmailResult.AccessToken);
        Assert.Null(wrongPassResult.User);
        Assert.Null(unknownEmailResult.User);
        Assert.Equal("Invalid email or password.", wrongPassResult.Error);
        Assert.Equal("Invalid email or password.", unknownEmailResult.Error);
    }

    [Fact]
    public async Task Login_WhenAuditWriteFails_RollsBackFailedCountLockoutAndSuccessResetAtomically()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var setupSp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        const string password = "StrongAtomicPassword#2026!";
        var email = $"atomic_audit_{Guid.NewGuid():N}@enterprise.tn";
        var userId = Guid.NewGuid();

        using (var scope = setupSp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var u = new User(userId, tenantId, email, hasher.HashPassword(null!, password), UserRole.Admin, clock.UtcNow, isActive: true);
            for (var i = 0; i < 4; i++)
            {
                u.RecordFailedLogin(clock.UtcNow, maxAttempts: 5);
            }
            db.Users.Add(u);
            await db.SaveChangesAsync();
        }

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(NullLoggerProvider.Instance));
        services.AddSingleton<ISystemClock>(clock);
        services.AddSingleton<IHostEnvironment>(new TestHostEnv());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));
        services.AddIdentityModule();
        services.AddAuditModule();
        services.RemoveAll<IAuditLogWriter>();
        services.AddScoped<IAuditLogWriter>(_ => new ThrowingAuditLogWriter());

        await using var failingSp = services.BuildServiceProvider();

        // 1. 5th failed login throws when audit fails and rolls back failed_attempt_count (stays 4) & lockout_end (stays null)
        using (var scope = failingSp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                auth.LoginAsync(new LoginCommand(email, "WrongPassword#123!")));
        }

        // 2. Valid login throws when audit fails and rolls back failed_attempt_count reset (stays 4)
        using (var scope = failingSp.CreateScope())
        {
            var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                auth.LoginAsync(new LoginCommand(email, password)));
        }

        using (var scope = setupSp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == userId);
            Assert.Equal(4, user.FailedAttemptCount);
            Assert.Null(user.LockoutEnd);

            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            Assert.Equal(0, await auditDb.AuditLogs.CountAsync(a => a.TenantId == tenantId.Value && a.EntityId == userId.ToString()));
        }
    }

    [Fact]
    public async Task DeactivateUser_WritesUserDeactivatedAuditAtomically_AndSkipsAuditWhenAlreadyInactive()
    {
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var tenantId = TenantId.New();
        var sp = BuildServiceProvider(clock, tenantId);

        var hasher = new PasswordHasher<User>();
        var userId = Guid.NewGuid();
        var email = $"deactivate_audit_{Guid.NewGuid():N}@enterprise.tn";

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            db.Users.Add(new User(userId, tenantId, email, hasher.HashPassword(null!, "Pass#2026!"), UserRole.Accountant, clock.UtcNow, isActive: true));
            await db.SaveChangesAsync();
        }

        using (var scope = sp.CreateScope())
        {
            var verification = scope.ServiceProvider.GetRequiredService<ITenantUserVerificationService>();
            Assert.True(await verification.DeactivateUserInCurrentTenantAsync(userId));
            // Second call when already inactive is idempotent without writing duplicate audit entry.
            Assert.True(await verification.DeactivateUserInCurrentTenantAsync(userId));
        }

        using (var scope = sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == userId);
            Assert.False(user.IsActive);

            var auditDb = scope.ServiceProvider.GetRequiredService<AuditDbContext>();
            var events = await auditDb.AuditLogs
                .Where(a => a.TenantId == tenantId.Value && a.EntityId == userId.ToString() && a.Action == "UserDeactivated")
                .ToListAsync();
            var entry = Assert.Single(events);
            Assert.Equal("User", entry.EntityType);
            Assert.DoesNotContain(email, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class ThrowingAuditLogWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, System.Threading.CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated audit failure.");
    }

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }

        public SimpleTenantContext(TenantId tenantId)
        {
            CurrentTenantId = tenantId;
        }
    }
}
