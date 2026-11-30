namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Data;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Periodically deletes expired <c>invoicing.idempotency_keys</c> rows across all tenants (ADR 0006, A48).
/// Uses parameterized raw SQL without <see cref="ITenantContext"/> and without EF <c>IgnoreQueryFilters</c>,
/// coordinated across instances via a dedicated <see cref="NpgsqlConnection"/> holding a session-scoped non-blocking advisory lock.
/// </summary>
internal sealed class IdempotencyKeyCleanupWorker : BackgroundService
{
    // Fixed 64-bit key ("TEI_IDEM" + 0x01) shared across all API instances for non-blocking cleanup coordination.
    internal const long AdvisoryLockKey = 0x5445494944454D01L;

    private static readonly Action<ILogger, int, Exception?> LogCycleCompleted =
        LoggerMessage.Define<int>(
            LogLevel.Information,
            new EventId(214, "IdempotencyCleanupCycleCompleted"),
            "Idempotency cleanup cycle completed; deleted {DeletedCount} expired rows.");

    private static readonly Action<ILogger, Exception?> LogCycleSkippedLockHeld =
        LoggerMessage.Define(
            LogLevel.Debug,
            new EventId(215, "IdempotencyCleanupCycleSkipped"),
            "Skipped idempotency cleanup cycle because another instance holds the advisory lock.");

    private static readonly Action<ILogger, string, string, Exception?> LogCleanupFailed =
        LoggerMessage.Define<string, string>(
            LogLevel.Error,
            new EventId(216, "IdempotencyCleanupCycleFailed"),
            "Idempotency cleanup cycle failed with {ExceptionType}: {ExceptionMessage}");

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ISystemClock _clock;
    private readonly IdempotencyCleanupOptions _options;
    private readonly ILogger<IdempotencyKeyCleanupWorker> _logger;
    private readonly IConfiguration? _configuration;

    public IdempotencyKeyCleanupWorker(
        IServiceScopeFactory scopeFactory,
        ISystemClock clock,
        IOptions<IdempotencyCleanupOptions> options,
        ILogger<IdempotencyKeyCleanupWorker> logger,
        IConfiguration? configuration = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _configuration = configuration;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        try
        {
            await Task.Delay(_options.InitialDelay, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCleanupCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogCleanupFailed(
                    _logger,
                    ex.GetType().FullName ?? ex.GetType().Name,
                    ex.Message,
                    null);
            }

            try
            {
                await Task.Delay(_options.Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
        }
    }

    internal async Task<int> RunCleanupCycleAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var dataSource = scope.ServiceProvider.GetService<NpgsqlDataSource>();
        var connStr = _configuration?.GetConnectionString("DefaultConnection");

        NpgsqlConnection? lockConnection = null;
        if (dataSource is not null)
        {
            lockConnection = await dataSource.OpenConnectionAsync(cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(connStr))
        {
            lockConnection = new NpgsqlConnection(connStr);
            await lockConnection.OpenAsync(cancellationToken);
        }

        if (lockConnection is null)
        {
            return 0;
        }

        await using var ownedLockConnection = lockConnection;
        UnitOfWork? ownedUnitOfWork = null;
        var acquiredLock = false;
        try
        {
            acquiredLock = await TryAcquireSessionAdvisoryLockAsync(ownedLockConnection, cancellationToken);
            if (!acquiredLock)
            {
                LogCycleSkippedLockHeld(_logger, null);
                return 0;
            }

            var unitOfWork = scope.ServiceProvider.GetService<IUnitOfWork>();
            if (unitOfWork is null)
            {
                if (string.IsNullOrWhiteSpace(connStr))
                {
                    throw new InvalidOperationException(
                        "Unable to resolve IUnitOfWork or ConnectionStrings:DefaultConnection for idempotency cleanup batches.");
                }

                ownedUnitOfWork = new UnitOfWork(connStr);
                unitOfWork = ownedUnitOfWork;
            }

            if (unitOfWork.Connection.State != ConnectionState.Open)
            {
                await unitOfWork.Connection.OpenAsync(cancellationToken);
            }

            var nowUtc = _clock.UtcNow.ToUniversalTime();
            var totalDeleted = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                int deletedInBatch;
                _ = await unitOfWork.BeginTransactionAsync(cancellationToken);
                try
                {
                    deletedInBatch = await DeleteExpiredBatchAsync(
                        unitOfWork.Connection,
                        nowUtc,
                        _options.BatchSize,
                        cancellationToken);

                    await unitOfWork.CommitAsync(cancellationToken);
                }
                catch
                {
                    try
                    {
                        await unitOfWork.RollbackAsync(CancellationToken.None);
                    }
                    catch
                    {
                        // Ignore rollback failures on faulted connections to preserve original exception.
                    }

                    throw;
                }

                totalDeleted += deletedInBatch;
                if (deletedInBatch < _options.BatchSize)
                {
                    break;
                }
            }

            LogCycleCompleted(_logger, totalDeleted, null);
            return totalDeleted;
        }
        finally
        {
            if (acquiredLock)
            {
                try
                {
                    if (ownedLockConnection.State == ConnectionState.Open)
                    {
                        await ReleaseSessionAdvisoryLockAsync(ownedLockConnection, CancellationToken.None);
                    }
                }
                catch
                {
                    // Closing/disposing the dedicated connection terminates/resets its PostgreSQL session as backup;
                    // explicit unlock runs beforehand on the exact same physical session connection.
                }
            }

            if (ownedUnitOfWork is not null)
            {
                await ownedUnitOfWork.DisposeAsync();
            }
        }
    }

    private static async Task<bool> TryAcquireSessionAdvisoryLockAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT pg_try_advisory_lock(@lockKey);";

        var lockParam = cmd.CreateParameter();
        lockParam.ParameterName = "@lockKey";
        lockParam.Value = AdvisoryLockKey;
        cmd.Parameters.Add(lockParam);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is true;
    }

    private static async Task ReleaseSessionAdvisoryLockAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT pg_advisory_unlock(@lockKey);";

        var lockParam = cmd.CreateParameter();
        lockParam.ParameterName = "@lockKey";
        lockParam.Value = AdvisoryLockKey;
        cmd.Parameters.Add(lockParam);

        await cmd.ExecuteScalarAsync(cancellationToken);
    }

    private static async Task<int> DeleteExpiredBatchAsync(
        DbConnection connection,
        DateTimeOffset nowUtc,
        int batchSize,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = @"
DELETE FROM invoicing.idempotency_keys
WHERE (tenant_id, key) IN (
    SELECT tenant_id, key
    FROM invoicing.idempotency_keys
    WHERE expires_at <= @now
    ORDER BY expires_at ASC, tenant_id ASC, key ASC
    LIMIT @batchSize
);";

        var nowParam = cmd.CreateParameter();
        nowParam.ParameterName = "@now";
        nowParam.Value = nowUtc;
        cmd.Parameters.Add(nowParam);

        var batchParam = cmd.CreateParameter();
        batchParam.ParameterName = "@batchSize";
        batchParam.Value = batchSize;
        cmd.Parameters.Add(batchParam);

        return await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
