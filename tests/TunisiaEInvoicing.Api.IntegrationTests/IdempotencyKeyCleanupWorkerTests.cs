namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class IdempotencyKeyCleanupWorkerTests
{
    private readonly ApiPostgresFixture _fixture;

    public IdempotencyKeyCleanupWorkerTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class ControllableClock(DateTimeOffset utcNow) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }

    private sealed class ClockTimeProvider(ISystemClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }

    private sealed class UnitOfWorkCounter
    {
        public int CommitCalls;
    }

    private sealed class TrackingUnitOfWork(string connectionString, UnitOfWorkCounter counter) : IUnitOfWork
    {
        private readonly UnitOfWork _inner = new(connectionString);

        public DbConnection Connection => _inner.Connection;
        public IDbContextTransaction? CurrentTransaction => _inner.CurrentTransaction;

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
            => _inner.BeginTransactionAsync(cancellationToken);

        public void Enlist(DbContext dbContext)
            => _inner.Enlist(dbContext);

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.CommitCalls);
            await _inner.CommitAsync(cancellationToken);
        }

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => _inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class FailAttemptState
    {
        public int Attempts;
    }

    private sealed class TransientFirstTransactionFailUnitOfWork(string connectionString, FailAttemptState state) : IUnitOfWork
    {
        private readonly UnitOfWork _inner = new(connectionString);

        public DbConnection Connection => _inner.Connection;
        public IDbContextTransaction? CurrentTransaction => _inner.CurrentTransaction;

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref state.Attempts) == 1)
            {
                throw new NpgsqlException("Simulated transient connection failure during idempotency cleanup.");
            }

            return _inner.BeginTransactionAsync(cancellationToken);
        }

        public void Enlist(DbContext dbContext)
            => _inner.Enlist(dbContext);

        public Task CommitAsync(CancellationToken cancellationToken = default)
            => _inner.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => _inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class DelayedSecondBatchUnitOfWork(
        string connectionString,
        TaskCompletionSource enteredSecondBatch,
        TaskCompletionSource releaseSecondBatch) : IUnitOfWork
    {
        private readonly UnitOfWork _inner = new(connectionString);
        private int _beginCalls;

        public DbConnection Connection => _inner.Connection;
        public IDbContextTransaction? CurrentTransaction => _inner.CurrentTransaction;

        public async Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _beginCalls);
            if (call == 2)
            {
                enteredSecondBatch.TrySetResult();
                await releaseSecondBatch.Task.WaitAsync(cancellationToken);
            }

            return await _inner.BeginTransactionAsync(cancellationToken);
        }

        public void Enlist(DbContext dbContext)
            => _inner.Enlist(dbContext);

        public Task CommitAsync(CancellationToken cancellationToken = default)
            => _inner.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => _inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class ThrowOnCommitBatchUnitOfWork(string connectionString) : IUnitOfWork
    {
        private readonly UnitOfWork _inner = new(connectionString);

        public DbConnection Connection => _inner.Connection;
        public IDbContextTransaction? CurrentTransaction => _inner.CurrentTransaction;

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
            => _inner.BeginTransactionAsync(cancellationToken);

        public void Enlist(DbContext dbContext)
            => _inner.Enlist(dbContext);

        public Task CommitAsync(CancellationToken cancellationToken = default)
            => throw new NpgsqlException("Simulated failure inside batch commit during idempotency cleanup.");

        public Task RollbackAsync(CancellationToken cancellationToken = default)
            => _inner.RollbackAsync(cancellationToken);

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public void Dispose() => _inner.Dispose();
    }

    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private ServiceProvider BuildWorkerProviderWithoutTenantContext(
        ISystemClock clock,
        bool enabled = true,
        TimeSpan? interval = null,
        int batchSize = 1000,
        TimeSpan? initialDelay = null,
        Func<IServiceProvider, IUnitOfWork>? unitOfWorkFactory = null)
    {
        var configValues = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["ConnectionStrings:Runtime"] = _fixture.RuntimeConnectionString,
            ["Invoicing:Idempotency:Cleanup:Enabled"] = enabled.ToString(),
            ["Invoicing:Idempotency:Cleanup:Interval"] = (interval ?? TimeSpan.FromHours(1)).ToString(),
            ["Invoicing:Idempotency:Cleanup:BatchSize"] = batchSize.ToString(CultureInfo.InvariantCulture),
            ["Invoicing:Idempotency:Cleanup:InitialDelay"] = (initialDelay ?? TimeSpan.FromMinutes(1)).ToString()
        };

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(clock);
        services.AddLogging();
        services.AddSingleton(_ => NpgsqlDataSource.Create(_fixture.RuntimeConnectionString));
        services.AddScoped<IUnitOfWork>(sp => unitOfWorkFactory is not null
            ? unitOfWorkFactory(sp)
            : new UnitOfWork(_fixture.RuntimeConnectionString));

        services.AddInvoicingModule(config);

        return services.BuildServiceProvider();
    }

    private async Task ClearIdempotencyKeysAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM invoicing.idempotency_keys;";
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task InsertIdempotencyRowAsync(
        Guid tenantId,
        string key,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO invoicing.idempotency_keys
    (tenant_id, key, method, route_template, request_hash, response_status, resource_id, created_at, expires_at)
VALUES
    (@tenantId, @key, 'POST', '/api/v1/invoices', @requestHash, 201, @resourceId, @createdAt, @expiresAt);";
        cmd.Parameters.AddWithValue("@tenantId", tenantId);
        cmd.Parameters.AddWithValue("@key", key);
        cmd.Parameters.AddWithValue("@requestHash", new string('a', 64));
        cmd.Parameters.AddWithValue("@resourceId", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@createdAt", createdAt.ToUniversalTime());
        cmd.Parameters.AddWithValue("@expiresAt", expiresAt.ToUniversalTime());
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<(Guid TenantId, string Key)>> ReadRemainingKeysAsync()
    {
        var result = new List<(Guid, string)>();
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT tenant_id, key FROM invoicing.idempotency_keys ORDER BY expires_at, tenant_id, key;";
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            result.Add((reader.GetGuid(0), reader.GetString(1)));
        }
        return result;
    }

    private async Task<int> CountAllKeysAsync()
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM invoicing.idempotency_keys;";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private async Task<(TenantId TenantId, string Email, string Password)> SeedAdminWithProfileAsync(
        DateTimeOffset now)
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "CleanupAdminP@ss#2026!";
        var email = $"cleanup-admin-{Guid.NewGuid():N}@tenant.tn";

        await using (var idDb = _fixture.CreateIdentityContext())
        {
            idDb.Users.Add(new User(
                Guid.NewGuid(),
                tenantId,
                email,
                hasher.HashPassword(null!, password),
                UserRole.Admin,
                now,
                isActive: true));
            await idDb.SaveChangesAsync();
        }

        await using (var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            invDb.TenantProfiles.Add(new TenantProfile(
                tenantId,
                "Cleanup Test Supplier SARL",
                "1234567/A/A/M/000",
                "10 Avenue Habib Bourguiba, Tunis",
                now));
            await invDb.SaveChangesAsync();
        }

        return (tenantId, email, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("accessToken").GetString()!;
    }

    [Fact]
    public async Task Cleanup_DeletesExpiredRowsAcrossTenantsWithoutTenantContext_KeepsNonExpiredAndBoundaryNowPlus1s()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        await using var provider = BuildWorkerProviderWithoutTenantContext(clock);

        // Prove no ITenantContext is required or present in DI for worker execution
        Assert.Null(provider.GetService<ITenantContext>());

        var worker = provider.GetServices<IHostedService>()
            .OfType<IdempotencyKeyCleanupWorker>()
            .Single();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await InsertIdempotencyRowAsync(tenantA, "a-expired-1h-key-0001", now.AddHours(-25), now.AddHours(-1));
        await InsertIdempotencyRowAsync(tenantA, "a-boundary-exact-0001", now.AddHours(-24), now);
        await InsertIdempotencyRowAsync(tenantA, "a-keep-plus-1s-000001", now.AddHours(-23), now.AddSeconds(1));
        await InsertIdempotencyRowAsync(tenantA, "a-keep-plus-24h-00001", now, now.AddHours(24));

        await InsertIdempotencyRowAsync(tenantB, "b-expired-5m-key-0001", now.AddHours(-25), now.AddMinutes(-5));
        await InsertIdempotencyRowAsync(tenantB, "b-boundary-exact-0001", now.AddHours(-24), now);
        await InsertIdempotencyRowAsync(tenantB, "b-keep-plus-1s-000001", now.AddHours(-23), now.AddSeconds(1));

        var deletedCount = await worker.RunCleanupCycleAsync();
        Assert.Equal(4, deletedCount);

        var remaining = await ReadRemainingKeysAsync();
        Assert.Equal(3, remaining.Count);
        Assert.Contains((tenantA, "a-keep-plus-1s-000001"), remaining);
        Assert.Contains((tenantA, "a-keep-plus-24h-00001"), remaining);
        Assert.Contains((tenantB, "b-keep-plus-1s-000001"), remaining);
        Assert.DoesNotContain(remaining, x => x.Key == "a-expired-1h-key-0001");
        Assert.DoesNotContain(remaining, x => x.Key == "a-boundary-exact-0001");
        Assert.DoesNotContain(remaining, x => x.Key == "b-expired-5m-key-0001");
        Assert.DoesNotContain(remaining, x => x.Key == "b-boundary-exact-0001");
    }

    [Fact]
    public async Task Cleanup_Batching_Deletes2500ExpiredRowsInOneCycleWithBatchSize1000()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 14, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        var counter = new UnitOfWorkCounter();

        await using var provider = BuildWorkerProviderWithoutTenantContext(
            clock,
            batchSize: 1000,
            unitOfWorkFactory: _ => new TrackingUnitOfWork(_fixture.ConnectionString, counter));

        var worker = provider.GetServices<IHostedService>()
            .OfType<IdempotencyKeyCleanupWorker>()
            .Single();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO invoicing.idempotency_keys
    (tenant_id, key, method, route_template, request_hash, response_status, resource_id, created_at, expires_at)
SELECT
    CASE WHEN g % 2 = 0 THEN @tenantA ELSE @tenantB END,
    'batch-exp-key-' || LPAD(g::text, 6, '0'),
    'POST',
    '/api/v1/invoices',
    @hash,
    201,
    gen_random_uuid(),
    @createdAt,
    @expiresAt
FROM generate_series(1, 2500) AS g;";
            cmd.Parameters.AddWithValue("@tenantA", tenantA);
            cmd.Parameters.AddWithValue("@tenantB", tenantB);
            cmd.Parameters.AddWithValue("@hash", new string('b', 64));
            cmd.Parameters.AddWithValue("@createdAt", now.AddHours(-25));
            cmd.Parameters.AddWithValue("@expiresAt", now.AddHours(-1));
            await cmd.ExecuteNonQueryAsync();
        }

        await InsertIdempotencyRowAsync(tenantA, "batch-keep-valid-0001", now, now.AddHours(1));
        await InsertIdempotencyRowAsync(tenantB, "batch-keep-valid-0002", now, now.AddHours(2));

        var deletedCount = await worker.RunCleanupCycleAsync();
        Assert.Equal(2500, deletedCount);
        Assert.Equal(3, Volatile.Read(ref counter.CommitCalls)); // 1000 + 1000 + 500
        Assert.Equal(2, await CountAllKeysAsync());
    }

    [Fact]
    public async Task Cleanup_WhenAdvisoryLockHeld_SkipsWithoutBlocking_ThenDeletesAfterRelease()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 16, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        await using var provider = BuildWorkerProviderWithoutTenantContext(clock);

        var worker = provider.GetServices<IHostedService>()
            .OfType<IdempotencyKeyCleanupWorker>()
            .Single();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await InsertIdempotencyRowAsync(tenantA, "lock-held-expired-a-01", now.AddHours(-25), now.AddMinutes(-5));
        await InsertIdempotencyRowAsync(tenantB, "lock-held-expired-b-01", now.AddHours(-25), now.AddMinutes(-5));

        await using (var holderConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await holderConn.OpenAsync();
            await using (var lockCmd = holderConn.CreateCommand())
            {
                lockCmd.CommandText = "SELECT pg_advisory_lock(@lockKey);";
                lockCmd.Parameters.AddWithValue("@lockKey", IdempotencyKeyCleanupWorker.AdvisoryLockKey);
                await lockCmd.ExecuteScalarAsync();
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var sw = Stopwatch.StartNew();
            var deletedWhileHeld = await worker.RunCleanupCycleAsync(cts.Token);
            sw.Stop();

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Cleanup blocked for {sw.Elapsed} while advisory lock was held.");
            Assert.Equal(0, deletedWhileHeld);
            Assert.Equal(2, await CountAllKeysAsync());

            await using (var unlockCmd = holderConn.CreateCommand())
            {
                unlockCmd.CommandText = "SELECT pg_advisory_unlock(@lockKey);";
                unlockCmd.Parameters.AddWithValue("@lockKey", IdempotencyKeyCleanupWorker.AdvisoryLockKey);
                Assert.True(Convert.ToBoolean(await unlockCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }
        }

        var deletedAfterRelease = await worker.RunCleanupCycleAsync();
        Assert.Equal(2, deletedAfterRelease);
        Assert.Equal(0, await CountAllKeysAsync());
    }

    [Fact]
    public async Task Cleanup_TwoWorkerInstances_SecondSkipsWithoutBlockingWhileFirstMidCycle_ThenDeletesRemaining()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 17, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        var enteredSecondBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondBatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider1 = BuildWorkerProviderWithoutTenantContext(
            clock,
            batchSize: 2,
            unitOfWorkFactory: _ => new DelayedSecondBatchUnitOfWork(
                _fixture.ConnectionString,
                enteredSecondBatch,
                releaseSecondBatch));
        await using var provider2 = BuildWorkerProviderWithoutTenantContext(clock, batchSize: 1000);

        var worker1 = provider1.GetServices<IHostedService>()
            .OfType<IdempotencyKeyCleanupWorker>()
            .Single();
        var worker2 = provider2.GetServices<IHostedService>()
            .OfType<IdempotencyKeyCleanupWorker>()
            .Single();

        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        await InsertIdempotencyRowAsync(tenantA, "two-inst-exp-a-0001", now.AddHours(-26), now.AddMinutes(-15));
        await InsertIdempotencyRowAsync(tenantB, "two-inst-exp-b-0002", now.AddHours(-26), now.AddMinutes(-10));
        await InsertIdempotencyRowAsync(tenantA, "two-inst-exp-a-0003", now.AddHours(-26), now.AddMinutes(-5));

        var worker1Task = worker1.RunCleanupCycleAsync();
        await enteredSecondBatch.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While instance 1 holds its dedicated advisory-lock connection mid-loop (after batch 1 committed 2 rows),
        // instance 2 must see the lock held, skip immediately without blocking, and delete 0 rows.
        var sw = Stopwatch.StartNew();
        var deletedByWorker2 = await worker2.RunCleanupCycleAsync();
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"Instance 2 blocked for {sw.Elapsed} while instance 1 held the lock.");
        Assert.Equal(0, deletedByWorker2);
        Assert.Equal(1, await CountAllKeysAsync());

        releaseSecondBatch.TrySetResult();
        var deletedByWorker1 = await worker1Task;
        Assert.Equal(3, deletedByWorker1);
        Assert.Equal(0, await CountAllKeysAsync());

        // After instance 1 exits its cycle and releases its dedicated lock connection, instance 2 can run cleanup normally.
        await InsertIdempotencyRowAsync(tenantB, "two-inst-exp-b-0004", now.AddHours(-26), now.AddMinutes(-1));
        var followUpDeleted = await worker2.RunCleanupCycleAsync();
        Assert.Equal(1, followUpDeleted);
        Assert.Equal(0, await CountAllKeysAsync());
    }

    [Fact]
    public async Task Cleanup_AdvisoryLockRelease_SeparateRawConnectionCanAcquireAfterCompletedAndFaultedCycle()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 17, 30, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        var tenantId = Guid.NewGuid();

        // 1. Completed cycle releases advisory lock explicitly on its dedicated connection
        await using (var completedProvider = BuildWorkerProviderWithoutTenantContext(clock))
        {
            var worker = completedProvider.GetServices<IHostedService>()
                .OfType<IdempotencyKeyCleanupWorker>()
                .Single();

            await InsertIdempotencyRowAsync(tenantId, "release-ok-exp-0001", now.AddHours(-26), now.AddMinutes(-5));
            var deleted = await worker.RunCleanupCycleAsync();
            Assert.Equal(1, deleted);

            await AssertSeparateRawConnectionCanAcquireAndReleaseLockAsync();
        }

        // 2. Cycle that throws mid-batch still rolls back the batch transaction and explicitly unlocks on its dedicated connection
        await using (var faultProvider = BuildWorkerProviderWithoutTenantContext(
            clock,
            unitOfWorkFactory: _ => new ThrowOnCommitBatchUnitOfWork(_fixture.ConnectionString)))
        {
            var faultWorker = faultProvider.GetServices<IHostedService>()
                .OfType<IdempotencyKeyCleanupWorker>()
                .Single();

            await InsertIdempotencyRowAsync(tenantId, "release-fail-exp-001", now.AddHours(-26), now.AddMinutes(-5));
            await Assert.ThrowsAsync<NpgsqlException>(() => faultWorker.RunCleanupCycleAsync());
            Assert.Equal(1, await CountAllKeysAsync());

            await AssertSeparateRawConnectionCanAcquireAndReleaseLockAsync();
        }
    }

    private async Task AssertSeparateRawConnectionCanAcquireAndReleaseLockAsync()
    {
        var unpooledConnStr = new NpgsqlConnectionStringBuilder(_fixture.ConnectionString)
        {
            Pooling = false
        }.ConnectionString;

        await using var rawConn = new NpgsqlConnection(unpooledConnStr);
        await rawConn.OpenAsync();

        await using var lockCmd = rawConn.CreateCommand();
        lockCmd.CommandText = "SELECT pg_try_advisory_lock(@lockKey);";
        lockCmd.Parameters.AddWithValue("@lockKey", IdempotencyKeyCleanupWorker.AdvisoryLockKey);
        var acquired = Assert.IsType<bool>(await lockCmd.ExecuteScalarAsync());
        Assert.True(acquired, "Expected separate raw PostgreSQL connection to acquire worker advisory lock after cycle exit.");

        await using var unlockCmd = rawConn.CreateCommand();
        unlockCmd.CommandText = "SELECT pg_advisory_unlock(@lockKey);";
        unlockCmd.Parameters.AddWithValue("@lockKey", IdempotencyKeyCleanupWorker.AdvisoryLockKey);
        var unlocked = Assert.IsType<bool>(await unlockCmd.ExecuteScalarAsync());
        Assert.True(unlocked, "Expected separate raw PostgreSQL connection to release the acquired advisory lock.");
    }

    [Fact]
    public async Task Cleanup_TransientDatabaseFailure_LogsErrorWithoutLeakingKeysOrTenants_AndNextCycleSucceeds()
    {
        await ClearIdempotencyKeysAsync();

        var now = new DateTimeOffset(2026, 6, 1, 18, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(now);
        var tenantId = Guid.NewGuid();
        const string expiredSecretKey = "fault-secret-expired-key-0001";
        const string activeSecretKey = "fault-secret-active-key-0002";

        await InsertIdempotencyRowAsync(tenantId, expiredSecretKey, now.AddHours(-26), now.AddMinutes(-10));
        await InsertIdempotencyRowAsync(tenantId, activeSecretKey, now, now.AddHours(12));

        var sink = new InMemoryLogSink();
        var attemptState = new FailAttemptState();

        using (var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "true");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:InitialDelay", "00:00:00.050");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Interval", "00:00:00.100");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:BatchSize", "100");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.RemoveAll<ISystemClock>();
                services.AddSingleton<ISystemClock>(clock);
                services.RemoveAll<IUnitOfWork>();
                services.AddScoped<IUnitOfWork>(_ =>
                    new TransientFirstTransactionFailUnitOfWork(_fixture.RuntimeConnectionString, attemptState));
            });
        }))
        {
            _ = factory.CreateClient();

            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                var hasError = sink.Events.Any(e =>
                    e.Level == LogEventLevel.Error &&
                    e.RenderMessage(CultureInfo.InvariantCulture).Contains("NpgsqlException", StringComparison.Ordinal));
                var hasCompletion = sink.Events.Any(e =>
                    e.Level == LogEventLevel.Information &&
                    e.RenderMessage(CultureInfo.InvariantCulture).Contains("deleted 1 expired rows", StringComparison.Ordinal));

                if (hasError && hasCompletion && await CountAllKeysAsync() == 1)
                {
                    break;
                }

                await Task.Delay(50);
            }
        }

        Assert.True(Volatile.Read(ref attemptState.Attempts) >= 2, "Expected at least one failed attempt and one successful retry cycle.");

        var remaining = await ReadRemainingKeysAsync();
        Assert.Single(remaining);
        Assert.Equal((tenantId, activeSecretKey), remaining[0]);

        var errorLogs = sink.Events
            .Where(e => e.Level == LogEventLevel.Error &&
                        e.MessageTemplate.Text.Contains("Idempotency cleanup cycle failed", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(errorLogs);
        Assert.All(errorLogs, e =>
        {
            Assert.Null(e.Exception);
            var msg = e.RenderMessage(CultureInfo.InvariantCulture);
            Assert.Contains("NpgsqlException", msg, StringComparison.Ordinal);
            Assert.Contains("Simulated transient connection failure", msg, StringComparison.Ordinal);
        });

        var infoLogs = sink.Events
            .Where(e => e.Level == LogEventLevel.Information &&
                        e.MessageTemplate.Text.Contains("Idempotency cleanup cycle completed", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(infoLogs);

        var forbiddenStrings = new[]
        {
            expiredSecretKey,
            activeSecretKey,
            tenantId.ToString("D"),
            now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
        };

        foreach (var logEvent in sink.Events)
        {
            var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            foreach (var secret in forbiddenStrings)
            {
                Assert.DoesNotContain(secret, rendered, StringComparison.OrdinalIgnoreCase);
                foreach (var prop in logEvent.Properties.Values)
                {
                    Assert.DoesNotContain(secret, prop.ToString(), StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Theory]
    [InlineData("Invoicing:Idempotency:Cleanup:Interval", "00:00:00")]
    [InlineData("Invoicing:Idempotency:Cleanup:Interval", "-00:01:00")]
    [InlineData("Invoicing:Idempotency:Cleanup:BatchSize", "0")]
    [InlineData("Invoicing:Idempotency:Cleanup:BatchSize", "-1")]
    [InlineData("Invoicing:Idempotency:Cleanup:InitialDelay", "00:00:00")]
    [InlineData("Invoicing:Idempotency:Cleanup:InitialDelay", "-00:00:15")]
    public void Cleanup_StartupOptionsValidation_RejectsZeroAndNegativeValues(string settingKey, string invalidValue)
    {
        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "true");
            builder.UseSetting(settingKey, invalidValue);
        });

        var ex = Assert.Throws<OptionsValidationException>(() => _ = factory.Server);
        Assert.Contains(settingKey, ex.Message, StringComparison.Ordinal);
        Assert.Contains("positive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Cleanup_EndToEnd_ExpiredAndCleanedUpKey_CanBeReusedToCreateNewResource()
    {
        await ClearIdempotencyKeysAsync();

        var t0 = new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero);
        var clock = new ControllableClock(t0);
        var (tenantId, email, password) = await SeedAdminWithProfileAsync(t0);
        const string key = "e2e-cleanup-reuse-key-0001";

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "true");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:InitialDelay", "00:00:00.050");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Interval", "00:00:00.050");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:BatchSize", "100");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISystemClock>();
                services.AddSingleton<ISystemClock>(clock);
                services.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
                    Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme,
                    options =>
                    {
                        options.TimeProvider = new ClockTimeProvider(clock);
                        options.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, parameters) =>
                        {
                            var now = clock.UtcNow.UtcDateTime;
                            var skew = parameters?.ClockSkew ?? TimeSpan.Zero;
                            if (notBefore.HasValue && now + skew < notBefore.Value)
                            {
                                return false;
                            }

                            if (expires.HasValue && now - skew >= expires.Value)
                            {
                                return false;
                            }

                            return expires.HasValue;
                        };
                    });
            });
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        static object BuildDraft(decimal unitPrice) => new
        {
            issueDate = "2026-06-01",
            customer = new
            {
                name = "Cleanup E2E Client SARL",
                address = "Tunis",
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines = new[]
            {
                new
                {
                    description = "Advisory",
                    quantity = 1m,
                    unitPriceExclTax = unitPrice,
                    vatRate = 0.19m
                }
            }
        };

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(BuildDraft(100m))
        };
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        using var doc1 = JsonDocument.Parse(await resp1.Content.ReadAsStringAsync());
        var id1 = doc1.RootElement.GetProperty("id").GetGuid();

        Assert.Equal(1, await CountAllKeysAsync());

        // Advance clock beyond 24h TTL and let the running BackgroundService purge the expired row
        clock.UtcNow = clock.UtcNow.AddHours(24).AddMinutes(1);
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && await CountAllKeysAsync() > 0)
        {
            await Task.Delay(50);
        }

        Assert.Equal(0, await CountAllKeysAsync());

        // Re-authenticate at advanced clock and reuse the cleaned-up key with a new payload -> 201 Created, new resource
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(BuildDraft(250m))
        };
        req2.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Created, resp2.StatusCode);
        Assert.False(resp2.Headers.Contains("Idempotent-Replayed"));

        using var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync());
        var id2 = doc2.RootElement.GetProperty("id").GetGuid();
        Assert.NotEqual(id1, id2);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(2, await db.Invoices.CountAsync());
        var newStoredKey = await db.IdempotencyKeys.SingleAsync();
        Assert.Equal(id2, newStoredKey.ResourceId);
    }
}
