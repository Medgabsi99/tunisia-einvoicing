namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Submission.Persistence;

internal interface ISubmissionRandom
{
    double NextDouble();
}

internal sealed class SystemSubmissionRandom : ISubmissionRandom
{
    public double NextDouble() => Random.Shared.NextDouble();
}

internal interface ISubmissionWorkerHooks
{
    Task BeforeOutcomeWriteAsync(Guid submissionId, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class NoOpSubmissionWorkerHooks : ISubmissionWorkerHooks
{
}

/// <summary>
/// Outbox-style leased background worker claiming due rows from <c>submission.submissions</c>
/// with <c>FOR UPDATE SKIP LOCKED</c>, claim-token fencing, increment-at-claim accounting,
/// poison-row reaping, pre-call lease renewal, archived-time XMLDSig verification against
/// persisted signer thumbprints, Mock TTN gateway dispatch, and compact RS256 receipt verification.
/// </summary>
internal sealed class SubmissionWorker : BackgroundService
{
    private const string MaxAttemptsExceededCode = "submission.max_attempts_exceeded";
    private const string ClaimLostCode = "submission.claim_lost";

    private static readonly Action<ILogger, Exception?> LogWorkerDisabled =
        LoggerMessage.Define(
            LogLevel.Information,
            new EventId(7301, "SubmissionWorkerDisabled"),
            "Submission worker is disabled by configuration.");

    private static readonly Action<ILogger, Exception?> LogBatchLoopError =
        LoggerMessage.Define(
            LogLevel.Error,
            new EventId(7302, "SubmissionWorkerBatchError"),
            "Unexpected error during submission worker batch execution; will continue on next poll.");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogItemError =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Warning,
            new EventId(7303, "SubmissionWorkerItemError"),
            "Error processing claimed submission {SubmissionId} for invoice {InvoiceId} ({ExceptionType}); lease will recover if uncommitted.");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogSecurityDeadLetter =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Error,
            new EventId(7304, "SubmissionSecurityDeadLetter"),
            "Security verification failed for submission {SubmissionId} invoice {InvoiceId} with code {Code}; dead-lettered.");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogRegistered =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Information,
            new EventId(7305, "SubmissionRegistered"),
            "Submission {SubmissionId} for invoice {InvoiceId} completed as Registered ({RegistrationReference}).");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogRejected =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Information,
            new EventId(7306, "SubmissionRejected"),
            "Submission {SubmissionId} for invoice {InvoiceId} rejected by gateway with code {Code}.");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogRetryScheduled =
        LoggerMessage.Define<Guid, Guid, int, string>(
            LogLevel.Warning,
            new EventId(7307, "SubmissionRetryScheduled"),
            "Submission {SubmissionId} for invoice {InvoiceId} scheduled retry attempt {AttemptCount} after code {Code}.");

    private static readonly Action<ILogger, Guid, Guid, int, string, Exception?> LogDeadLettered =
        LoggerMessage.Define<Guid, Guid, int, string>(
            LogLevel.Error,
            new EventId(7308, "SubmissionDeadLettered"),
            "Submission {SubmissionId} for invoice {InvoiceId} dead-lettered after {AttemptCount} attempts with code {Code}.");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogClaimLost =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Warning,
            new EventId(7309, "SubmissionClaimLost"),
            "Abandoning outcome write for submission {SubmissionId} invoice {InvoiceId} ({Code}).");

    private sealed record ClaimedSubmission(
        Guid SubmissionId,
        Guid TenantId,
        Guid InvoiceId,
        int AttemptCount,
        Guid ClaimToken);

    private sealed record ReapedSubmission(
        Guid SubmissionId,
        Guid TenantId,
        Guid InvoiceId,
        int AttemptCount);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptions<SubmissionWorkerOptions> _optionsAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly ISubmissionRandom _random;
    private readonly ILogger<SubmissionWorker> _logger;
    private readonly NpgsqlDataSource? _dataSource;
    private readonly ISubmissionWorkerHooks _hooks;

    public SubmissionWorker(
        IServiceScopeFactory scopeFactory,
        IOptions<SubmissionWorkerOptions> optionsAccessor,
        TimeProvider timeProvider,
        ISubmissionRandom random,
        ILogger<SubmissionWorker> logger,
        NpgsqlDataSource? dataSource = null,
        ISubmissionWorkerHooks? hooks = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _optionsAccessor = optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _random = random ?? throw new ArgumentNullException(nameof(random));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _dataSource = dataSource;
        _hooks = hooks ?? new NoOpSubmissionWorkerHooks();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _optionsAccessor.Value;
        if (!options.Enabled)
        {
            LogWorkerDisabled(_logger, null);
            return;
        }

        if (_dataSource is null)
        {
            throw new InvalidOperationException("SubmissionWorker requires a registered NpgsqlDataSource when Enabled is true.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessSingleBatchAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogBatchLoopError(_logger, ex);
            }

            try
            {
                await Task.Delay(options.PollInterval, _timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    internal async Task<int> ProcessSingleBatchAsync(CancellationToken cancellationToken)
    {
        var options = _optionsAccessor.Value;
        var claimed = await ReapAndClaimDueBatchAsync(options, cancellationToken);
        if (claimed.Count == 0)
        {
            return 0;
        }

        var processed = 0;
        foreach (var item in claimed)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                await ProcessClaimedItemAsync(item, options, cancellationToken);
                processed++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Graceful shutdown leaves lease to expire cleanly without wrong state changes.
                throw;
            }
            catch (Exception ex)
            {
                LogItemError(_logger, item.SubmissionId, item.InvoiceId, ex.GetType().Name, null);
            }
        }

        return processed;
    }

    private async Task<List<ClaimedSubmission>> ReapAndClaimDueBatchAsync(
        SubmissionWorkerOptions options,
        CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            throw new InvalidOperationException("SubmissionWorker requires a registered NpgsqlDataSource.");
        }

        using var activity = TunisiaEInvoicingTelemetry.StartSubmissionWorkerClaim();

        var now = _timeProvider.GetUtcNow();
        var leaseExpiresAt = now.Add(options.LeaseDuration);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        var submissionDb = scope.ServiceProvider.GetRequiredService<SubmissionDbContext>();
        var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditLogWriter>();
        var bgTenant = scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>();

        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var conn = submissionDb.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(cancellationToken);
            }

            var dbTx = submissionDb.Database.CurrentTransaction!.GetDbTransaction();

            // 1. Reaper: dead-letter expired/due rows that have already consumed MaxAttempts claims.
            // Order by TenantId deterministically before acquiring per-tenant audit hash-chain head locks.
            var reaped = await ReapPoisonRowsAsync(conn, dbTx, options, now, cancellationToken);
            foreach (var poison in reaped.OrderBy(p => p.TenantId))
            {
                bgTenant.SetTenant(new TenantId(poison.TenantId));
                try
                {
                    await auditWriter.WriteAsync(new AuditEntry(
                        Id: Guid.NewGuid(),
                        TenantId: poison.TenantId,
                        EntityType: "Invoice",
                        EntityId: poison.InvoiceId.ToString(),
                        Action: "SubmissionDeadLettered",
                        Details: MaxAttemptsExceededCode,
                        Timestamp: now), cancellationToken);
                }
                finally
                {
                    bgTenant.Clear();
                }

                LogDeadLettered(_logger, poison.SubmissionId, poison.InvoiceId, poison.AttemptCount, MaxAttemptsExceededCode, null);
            }

            // 2. Claim: claim due rows below MaxAttempts, increment attempt_count at claim time, and assign a fresh claim_token.
            var claimed = await ClaimRowsAsync(conn, dbTx, options, now, leaseExpiresAt, cancellationToken);

            await unitOfWork.CommitAsync(cancellationToken);
            TunisiaEInvoicingTelemetry.RecordSubmissionWorkerBatch(activity, claimed.Count, reaped.Count);
            return claimed;
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<List<ReapedSubmission>> ReapPoisonRowsAsync(
        DbConnection conn,
        DbTransaction tx,
        SubmissionWorkerOptions options,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
WITH expired_poison AS (
    SELECT id
    FROM submission.submissions
    WHERE ((state = @pendingState AND next_attempt_at <= @now)
        OR (state = @inFlightState AND lease_expires_at < @now))
      AND attempt_count >= @maxAttempts
    ORDER BY updated_at ASC, created_at ASC
    LIMIT @batchSize
    FOR UPDATE SKIP LOCKED
)
UPDATE submission.submissions s
SET state = @deadLetteredState,
    last_error_code = @maxAttemptsCode,
    lease_expires_at = NULL,
    claim_token = NULL,
    updated_at = @now
FROM expired_poison e
WHERE s.id = e.id
RETURNING s.id, s.tenant_id, s.invoice_id, s.attempt_count;";

        AddParameter(cmd, "@pendingState", (short)SubmissionState.Pending);
        AddParameter(cmd, "@inFlightState", (short)SubmissionState.InFlight);
        AddParameter(cmd, "@deadLetteredState", (short)SubmissionState.DeadLettered);
        AddParameter(cmd, "@maxAttempts", options.MaxAttempts);
        AddParameter(cmd, "@maxAttemptsCode", MaxAttemptsExceededCode);
        AddParameter(cmd, "@now", now);
        AddParameter(cmd, "@batchSize", options.BatchSize);

        var rows = new List<ReapedSubmission>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new ReapedSubmission(
                SubmissionId: reader.GetGuid(0),
                TenantId: reader.GetGuid(1),
                InvoiceId: reader.GetGuid(2),
                AttemptCount: reader.GetInt32(3)));
        }

        return rows;
    }

    private static async Task<List<ClaimedSubmission>> ClaimRowsAsync(
        DbConnection conn,
        DbTransaction tx,
        SubmissionWorkerOptions options,
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
WITH cte AS (
    SELECT id
    FROM submission.submissions
    WHERE ((state = @pendingState AND next_attempt_at <= @now)
        OR (state = @inFlightState AND lease_expires_at < @now))
      AND attempt_count < @maxAttempts
    ORDER BY next_attempt_at ASC, created_at ASC
    LIMIT @batchSize
    FOR UPDATE SKIP LOCKED
)
UPDATE submission.submissions s
SET state = @inFlightState,
    attempt_count = s.attempt_count + 1,
    lease_expires_at = @leaseExpiresAt,
    claim_token = gen_random_uuid(),
    updated_at = @now
FROM cte
WHERE s.id = cte.id
RETURNING s.id, s.tenant_id, s.invoice_id, s.attempt_count, s.claim_token;";

        AddParameter(cmd, "@pendingState", (short)SubmissionState.Pending);
        AddParameter(cmd, "@inFlightState", (short)SubmissionState.InFlight);
        AddParameter(cmd, "@maxAttempts", options.MaxAttempts);
        AddParameter(cmd, "@now", now);
        AddParameter(cmd, "@leaseExpiresAt", leaseExpiresAt);
        AddParameter(cmd, "@batchSize", options.BatchSize);

        var items = new List<ClaimedSubmission>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            items.Add(new ClaimedSubmission(
                SubmissionId: reader.GetGuid(0),
                TenantId: reader.GetGuid(1),
                InvoiceId: reader.GetGuid(2),
                AttemptCount: reader.GetInt32(3),
                ClaimToken: reader.GetGuid(4)));
        }

        return items;
    }

    private async Task<bool> TryRenewLeaseBeforeGatewayCallAsync(
        ClaimedSubmission item,
        SubmissionWorkerOptions options,
        CancellationToken cancellationToken)
    {
        if (_dataSource is null)
        {
            throw new InvalidOperationException("SubmissionWorker requires a registered NpgsqlDataSource.");
        }

        using var activity = TunisiaEInvoicingTelemetry.StartSubmissionWorkerClaim();

        var now = _timeProvider.GetUtcNow();
        var renewedLease = now.Add(options.LeaseDuration);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
UPDATE submission.submissions
SET lease_expires_at = @leaseExpiresAt,
    updated_at = @now
WHERE id = @id AND state = @inFlightState AND claim_token = @claimToken;";

        cmd.Parameters.AddWithValue("@leaseExpiresAt", renewedLease);
        cmd.Parameters.AddWithValue("@now", now);
        cmd.Parameters.AddWithValue("@id", item.SubmissionId);
        cmd.Parameters.AddWithValue("@inFlightState", (short)SubmissionState.InFlight);
        cmd.Parameters.AddWithValue("@claimToken", item.ClaimToken);

        var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    private async Task ProcessClaimedItemAsync(
        ClaimedSubmission item,
        SubmissionWorkerOptions options,
        CancellationToken cancellationToken)
    {
        using var attemptActivity = TunisiaEInvoicingTelemetry.StartSubmissionWorkerAttempt(item.AttemptCount);

        await using var scope = _scopeFactory.CreateAsyncScope();
        var bgTenant = scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>();
        bgTenant.SetTenant(new TenantId(item.TenantId));

        try
        {
            var invoiceStateService = scope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>();
            var signatureVerifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
            var gatewayClient = scope.ServiceProvider.GetRequiredService<IMockTtnGatewayClient>();
            var receiptVerifier = scope.ServiceProvider.GetRequiredService<IMockTtnReceiptVerifier>();
            var submissionDb = scope.ServiceProvider.GetRequiredService<SubmissionDbContext>();
            var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditLogWriter>();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            // 1. Load signed document + persisted signer identity through tenant-filtered Invoicing.Contracts.
            var doc = await invoiceStateService.GetSignedDocumentForSubmissionAsync(item.InvoiceId, cancellationToken);
            if (doc is null || doc.SignedDocumentBytes.Length == 0 || doc.SignedAt is null)
            {
                await _hooks.BeforeOutcomeWriteAsync(item.SubmissionId, cancellationToken);
                await TryFencedDeadLetterInTransactionAsync(
                    item,
                    submissionDb,
                    auditWriter,
                    unitOfWork,
                    "submission.signed_document_missing",
                    _timeProvider.GetUtcNow(),
                    cancellationToken,
                    attemptActivity: attemptActivity);
                return;
            }

            if (!string.Equals(doc.Status, "Submitted", StringComparison.Ordinal))
            {
                await _hooks.BeforeOutcomeWriteAsync(item.SubmissionId, cancellationToken);
                await TryFencedDeadLetterInTransactionAsync(
                    item,
                    submissionDb,
                    auditWriter,
                    unitOfWork,
                    "submission.invoice_state_mismatch",
                    _timeProvider.GetUtcNow(),
                    cancellationToken,
                    attemptActivity: attemptActivity);
                return;
            }

            if (string.IsNullOrWhiteSpace(doc.SignerCertificateThumbprint) || string.IsNullOrWhiteSpace(doc.SignerKind))
            {
                await _hooks.BeforeOutcomeWriteAsync(item.SubmissionId, cancellationToken);
                await TryFencedDeadLetterInTransactionAsync(
                    item,
                    submissionDb,
                    auditWriter,
                    unitOfWork,
                    "submission.signer_identity_missing",
                    _timeProvider.GetUtcNow(),
                    cancellationToken,
                    attemptActivity: attemptActivity);
                return;
            }

            // 2. Mandatory sender-side XMLDSig check verified at doc.SignedAt (archived-document overload semantics).
            var signatureCheck = signatureVerifier.Verify(
                doc.SignedDocumentBytes,
                doc.SignerCertificateThumbprint,
                doc.SignedAt.Value);

            if (!signatureCheck.IsValid)
            {
                const string sigInvalidCode = "submission.signature_invalid";
                LogSecurityDeadLetter(_logger, item.SubmissionId, item.InvoiceId, sigInvalidCode, null);
                await _hooks.BeforeOutcomeWriteAsync(item.SubmissionId, cancellationToken);
                await TryFencedDeadLetterInTransactionAsync(
                    item,
                    submissionDb,
                    auditWriter,
                    unitOfWork,
                    sigInvalidCode,
                    _timeProvider.GetUtcNow(),
                    cancellationToken,
                    attemptActivity: attemptActivity);
                return;
            }

            // 3. Fenced lease renewal immediately before gateway dispatch so claim loss aborts before HTTP send.
            var leaseRenewed = await TryRenewLeaseBeforeGatewayCallAsync(item, options, cancellationToken);
            if (!leaseRenewed)
            {
                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "ClaimLost", ClaimLostCode);
                LogClaimLost(_logger, item.SubmissionId, item.InvoiceId, ClaimLostCode, null);
                return;
            }

            // 4. Compute local SHA-256 and send with Idempotency-Key = submissionId.
            var localDocumentSha256 = Convert.ToHexStringLower(SHA256.HashData(doc.SignedDocumentBytes));
            var outcome = await gatewayClient.SubmitAsync(item.SubmissionId, doc.SignedDocumentBytes, cancellationToken);

            ReceiptVerificationResult? receiptResult = null;
            if (outcome.Kind == GatewayOutcomeKind.Accepted200)
            {
                receiptResult = await receiptVerifier.VerifyAsync(
                    outcome.Receipt!,
                    localDocumentSha256,
                    doc.SignedAt.Value,
                    cancellationToken);
            }

            // Deterministic test pause hook right before fenced outcome commit.
            await _hooks.BeforeOutcomeWriteAsync(item.SubmissionId, cancellationToken);

            var now = _timeProvider.GetUtcNow();

            switch (outcome.Kind)
            {
                case GatewayOutcomeKind.Accepted200:
                    {
                        if (!receiptResult!.IsValid)
                        {
                            const string securityCode = "submission.receipt_invalid";
                            LogSecurityDeadLetter(_logger, item.SubmissionId, item.InvoiceId, securityCode, null);
                            await TryFencedDeadLetterInTransactionAsync(
                                item,
                                submissionDb,
                                auditWriter,
                                unitOfWork,
                                securityCode,
                                now,
                                cancellationToken,
                                auditDetails: $"code={securityCode};receiptError={receiptResult.FailureCode}",
                                attemptActivity: attemptActivity);
                            return;
                        }

                        await unitOfWork.BeginTransactionAsync(cancellationToken);
                        try
                        {
                            var fencedWon = await TryApplyFencedOutcomeAsync(
                                submissionDb,
                                item,
                                SubmissionState.Succeeded,
                                nextAttemptAt: null,
                                lastErrorCode: null,
                                now,
                                cancellationToken);

                            if (!fencedWon)
                            {
                                await unitOfWork.RollbackAsync(CancellationToken.None);
                                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "ClaimLost", ClaimLostCode);
                                LogClaimLost(_logger, item.SubmissionId, item.InvoiceId, ClaimLostCode, null);
                                return;
                            }

                            await invoiceStateService.MarkRegisteredAsync(
                                new RegisterInvoiceReceiptCommand(
                                    InvoiceId: item.InvoiceId,
                                    RegistrationReference: receiptResult.RegistrationReference!,
                                    DocumentSha256: receiptResult.DocumentSha256!,
                                    RegisteredAt: receiptResult.RegisteredAt!.Value,
                                    Receipt: outcome.Receipt!,
                                    GatewayKeyId: receiptResult.GatewayKeyId!),
                                cancellationToken);

                            await auditWriter.WriteAsync(new AuditEntry(
                                Id: Guid.NewGuid(),
                                TenantId: item.TenantId,
                                EntityType: "Invoice",
                                EntityId: item.InvoiceId.ToString(),
                                Action: "InvoiceRegistered",
                                Details: $"RegistrationReference={receiptResult.RegistrationReference};KeyId={receiptResult.GatewayKeyId}",
                                Timestamp: now), cancellationToken);

                            await unitOfWork.CommitAsync(cancellationToken);
                            TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "Succeeded");
                            LogRegistered(_logger, item.SubmissionId, item.InvoiceId, receiptResult.RegistrationReference!, null);
                        }
                        catch
                        {
                            await unitOfWork.RollbackAsync(CancellationToken.None);
                            throw;
                        }

                        break;
                    }

                case GatewayOutcomeKind.Rejected422:
                    {
                        var rejectionCode = outcome.ErrorCode!;
                        await unitOfWork.BeginTransactionAsync(cancellationToken);
                        try
                        {
                            var fencedWon = await TryApplyFencedOutcomeAsync(
                                submissionDb,
                                item,
                                SubmissionState.Rejected,
                                nextAttemptAt: null,
                                lastErrorCode: rejectionCode,
                                now,
                                cancellationToken);

                            if (!fencedWon)
                            {
                                await unitOfWork.RollbackAsync(CancellationToken.None);
                                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "ClaimLost", ClaimLostCode);
                                LogClaimLost(_logger, item.SubmissionId, item.InvoiceId, ClaimLostCode, null);
                                return;
                            }

                            await invoiceStateService.MarkRejectedAsync(
                                new RejectInvoiceSubmissionCommand(item.InvoiceId, rejectionCode, now),
                                cancellationToken);

                            await auditWriter.WriteAsync(new AuditEntry(
                                Id: Guid.NewGuid(),
                                TenantId: item.TenantId,
                                EntityType: "Invoice",
                                EntityId: item.InvoiceId.ToString(),
                                Action: "InvoiceRejected",
                                Details: rejectionCode,
                                Timestamp: now), cancellationToken);

                            await unitOfWork.CommitAsync(cancellationToken);
                            TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "Rejected", TruncateCode(rejectionCode));
                            LogRejected(_logger, item.SubmissionId, item.InvoiceId, rejectionCode, null);
                        }
                        catch
                        {
                            await unitOfWork.RollbackAsync(CancellationToken.None);
                            throw;
                        }

                        break;
                    }

                case GatewayOutcomeKind.DeadLetter:
                    {
                        var deadCode = outcome.ErrorCode ?? "submission.response_invalid";
                        await TryFencedDeadLetterInTransactionAsync(
                            item,
                            submissionDb,
                            auditWriter,
                            unitOfWork,
                            deadCode,
                            now,
                            cancellationToken,
                            attemptActivity: attemptActivity);
                        break;
                    }

                case GatewayOutcomeKind.Transient:
                default:
                    {
                        var errorCode = outcome.ErrorCode ?? "submission.transient_failure";
                        if (item.AttemptCount >= options.MaxAttempts)
                        {
                            await TryFencedDeadLetterInTransactionAsync(
                                item,
                                submissionDb,
                                auditWriter,
                                unitOfWork,
                                errorCode,
                                now,
                                cancellationToken,
                                alsoAuditAttemptFailed: true,
                                attemptActivity: attemptActivity);
                        }
                        else
                        {
                            var delay = SubmissionRetryPolicy.ComputeNextRetryDelay(
                                item.AttemptCount,
                                outcome.RetryAfter,
                                options,
                                _random.NextDouble);
                            var nextAttemptAt = now.Add(delay);

                            await unitOfWork.BeginTransactionAsync(cancellationToken);
                            try
                            {
                                var fencedWon = await TryApplyFencedOutcomeAsync(
                                    submissionDb,
                                    item,
                                    SubmissionState.Pending,
                                    nextAttemptAt,
                                    TruncateCode(errorCode),
                                    now,
                                    cancellationToken);

                                if (!fencedWon)
                                {
                                    await unitOfWork.RollbackAsync(CancellationToken.None);
                                    TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "ClaimLost", ClaimLostCode);
                                    LogClaimLost(_logger, item.SubmissionId, item.InvoiceId, ClaimLostCode, null);
                                    return;
                                }

                                await auditWriter.WriteAsync(new AuditEntry(
                                    Id: Guid.NewGuid(),
                                    TenantId: item.TenantId,
                                    EntityType: "Invoice",
                                    EntityId: item.InvoiceId.ToString(),
                                    Action: "SubmissionAttemptFailed",
                                    Details: TruncateCode(errorCode),
                                    Timestamp: now), cancellationToken);

                                await unitOfWork.CommitAsync(cancellationToken);
                                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "Transient", TruncateCode(errorCode));
                                LogRetryScheduled(_logger, item.SubmissionId, item.InvoiceId, item.AttemptCount, errorCode, null);
                            }
                            catch
                            {
                                await unitOfWork.RollbackAsync(CancellationToken.None);
                                throw;
                            }
                        }

                        break;
                    }
            }
        }
        finally
        {
            bgTenant.Clear();
        }
    }

    private async Task<bool> TryFencedDeadLetterInTransactionAsync(
        ClaimedSubmission item,
        SubmissionDbContext submissionDb,
        IAuditLogWriter auditWriter,
        IUnitOfWork unitOfWork,
        string errorCode,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        string? auditDetails = null,
        bool alsoAuditAttemptFailed = false,
        System.Diagnostics.Activity? attemptActivity = null)
    {
        await unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var fencedWon = await TryApplyFencedOutcomeAsync(
                submissionDb,
                item,
                SubmissionState.DeadLettered,
                nextAttemptAt: null,
                TruncateCode(errorCode),
                now,
                cancellationToken);

            if (!fencedWon)
            {
                await unitOfWork.RollbackAsync(CancellationToken.None);
                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "ClaimLost", ClaimLostCode);
                LogClaimLost(_logger, item.SubmissionId, item.InvoiceId, ClaimLostCode, null);
                return false;
            }

            if (alsoAuditAttemptFailed)
            {
                await auditWriter.WriteAsync(new AuditEntry(
                    Id: Guid.NewGuid(),
                    TenantId: item.TenantId,
                    EntityType: "Invoice",
                    EntityId: item.InvoiceId.ToString(),
                    Action: "SubmissionAttemptFailed",
                    Details: TruncateCode(errorCode),
                    Timestamp: now), cancellationToken);
            }

            await auditWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: item.TenantId,
                EntityType: "Invoice",
                EntityId: item.InvoiceId.ToString(),
                Action: "SubmissionDeadLettered",
                Details: auditDetails ?? errorCode,
                Timestamp: now), cancellationToken);

            await unitOfWork.CommitAsync(cancellationToken);
            TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptActivity, "DeadLettered", TruncateCode(errorCode));
            LogDeadLettered(_logger, item.SubmissionId, item.InvoiceId, item.AttemptCount, errorCode, null);
            return true;
        }
        catch
        {
            await unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task<bool> TryApplyFencedOutcomeAsync(
        SubmissionDbContext submissionDb,
        ClaimedSubmission item,
        SubmissionState targetState,
        DateTimeOffset? nextAttemptAt,
        string? lastErrorCode,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var currentTx = submissionDb.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Fenced submission update requires an active transaction.");

        var conn = submissionDb.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = currentTx.GetDbTransaction();
        cmd.CommandText = @"
UPDATE submission.submissions
SET state = @targetState,
    next_attempt_at = COALESCE(@nextAttemptAt, next_attempt_at),
    lease_expires_at = NULL,
    claim_token = NULL,
    last_error_code = @lastErrorCode,
    updated_at = @now
WHERE id = @id
  AND state = @expectedInFlightState
  AND claim_token = @claimToken;";

        AddParameter(cmd, "@targetState", (short)targetState);
        AddParameter(cmd, "@nextAttemptAt", nextAttemptAt.HasValue ? nextAttemptAt.Value : DBNull.Value);
        AddParameter(cmd, "@lastErrorCode", lastErrorCode is not null ? TruncateCode(lastErrorCode) : DBNull.Value);
        AddParameter(cmd, "@now", now);
        AddParameter(cmd, "@id", item.SubmissionId);
        AddParameter(cmd, "@expectedInFlightState", (short)SubmissionState.InFlight);
        AddParameter(cmd, "@claimToken", item.ClaimToken);

        var affected = await cmd.ExecuteNonQueryAsync(cancellationToken);
        return affected == 1;
    }

    private static string TruncateCode(string code)
        => code.Length <= 128 ? code : code[..128];

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var p = command.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        command.Parameters.Add(p);
    }
}
