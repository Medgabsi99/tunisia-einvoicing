namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Submission.Persistence;

internal sealed class SubmissionService : ISubmissionService
{
    private static readonly Action<ILogger, Guid, Guid, Guid, Exception?> LogSubmissionQueued =
        LoggerMessage.Define<Guid, Guid, Guid>(
            LogLevel.Information,
            new EventId(7201, "InvoiceSubmissionQueued"),
            "Queued submission {SubmissionId} for invoice {InvoiceId} tenant {TenantId}.");

    private static readonly Action<ILogger, Guid, Guid, Guid, int, Exception?> LogSubmissionResubmitted =
        LoggerMessage.Define<Guid, Guid, Guid, int>(
            LogLevel.Information,
            new EventId(7202, "InvoiceSubmissionResubmitted"),
            "Resubmitted dead-lettered submission {SubmissionId} for invoice {InvoiceId} tenant {TenantId} (resubmit #{ResubmitCount}).");

    private readonly SubmissionDbContext _dbContext;
    private readonly IInvoiceSubmissionStateService _invoiceStateService;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SubmissionService> _logger;
    private readonly IOptions<SubmissionResubmitOptions> _resubmitOptionsAccessor;

    public SubmissionService(
        SubmissionDbContext dbContext,
        IInvoiceSubmissionStateService invoiceStateService,
        IAuditLogWriter auditLogWriter,
        IUnitOfWork unitOfWork,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        ILogger<SubmissionService> logger,
        IOptions<SubmissionResubmitOptions>? resubmitOptionsAccessor = null)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _invoiceStateService = invoiceStateService ?? throw new ArgumentNullException(nameof(invoiceStateService));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _resubmitOptionsAccessor = resubmitOptionsAccessor ?? Options.Create(new SubmissionResubmitOptions());
    }

    public async Task<SubmissionEnqueueResultDto> EnqueueAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            throw new SubmissionInvoiceNotFoundException();
        }

        using var activity = TunisiaEInvoicingTelemetry.StartInvoiceSubmit();

        var currentTenantId = _tenantContext.CurrentTenantId;
        var now = _timeProvider.GetUtcNow();

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            // 1. Lock and transition Signed -> Submitted via Invoicing.Contracts (participates in shared IUnitOfWork tx).
            await _invoiceStateService.MarkSubmittedAsync(invoiceId, now, cancellationToken);

            // 2. Persist Pending submission queue row in submission.submissions.
            var submission = SubmissionRecord.CreatePending(currentTenantId.Value, invoiceId, now);
            _dbContext.Submissions.Add(submission);
            await _dbContext.SaveChangesAsync(cancellationToken);

            // 3. Append InvoiceSubmissionQueued audit entry inside the same atomic transaction.
            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: currentTenantId.Value,
                EntityType: "Invoice",
                EntityId: invoiceId.ToString(),
                Action: "InvoiceSubmissionQueued",
                Details: $"SubmissionId={submission.Id}",
                Timestamp: now), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);

            TunisiaEInvoicingTelemetry.RecordInvoiceSubmitted(activity);

            LogSubmissionQueued(_logger, submission.Id, invoiceId, currentTenantId.Value, null);

            return new SubmissionEnqueueResultDto(
                submission.Id,
                invoiceId,
                submission.State.ToString(),
                submission.CreatedAt);
        }
        catch (InvoiceNotFoundException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw new SubmissionInvoiceNotFoundException();
        }
        catch (InvoiceNotSignedException ex)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw new SubmissionNotSignedException(ex.CurrentStatus);
        }
        catch (InvoiceAlreadySubmittedException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw new SubmissionAlreadySubmittedException();
        }
        catch (InvoiceSignerIdentityMissingException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw new SubmissionSignerIdentityMissingException();
        }
        catch (DbUpdateException dbEx) when (dbEx.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw new SubmissionAlreadySubmittedException();
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<SubmissionResubmitResultDto> ResubmitAsync(
        Guid invoiceId,
        Guid actorUserId,
        CancellationToken cancellationToken = default)
    {
        if (actorUserId == Guid.Empty)
        {
            throw new ArgumentException("Actor user ID is required.", nameof(actorUserId));
        }

        using var activity = TunisiaEInvoicingTelemetry.StartSubmissionResubmit();

        if (invoiceId == Guid.Empty)
        {
            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitRejected(activity, SubmissionInvoiceNotFoundException.ErrorCode);
            throw new SubmissionInvoiceNotFoundException();
        }

        var currentTenantId = _tenantContext.CurrentTenantId;
        var now = _timeProvider.GetUtcNow();

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            // 1. Check tenant-scoped invoice existence and Submitted state without IgnoreQueryFilters.
            var invoiceStatus = await _invoiceStateService.GetInvoiceStatusAsync(invoiceId, cancellationToken);
            if (invoiceStatus is null)
            {
                throw new SubmissionInvoiceNotFoundException();
            }

            if (!string.Equals(invoiceStatus, "Submitted", StringComparison.Ordinal))
            {
                throw new SubmissionNotResubmittableException(invoiceStatus);
            }

            // 2. Acquire exclusive FOR UPDATE lock on the single submission row for (tenant, invoice),
            //    serializing concurrent double-click resubmits under PostgreSQL READ COMMITTED.
            await LockSubmissionRowForUpdateAsync(currentTenantId.Value, invoiceId, cancellationToken);
            _dbContext.ChangeTracker.Clear();

            var submission = await _dbContext.Submissions
                .FirstOrDefaultAsync(s => s.InvoiceId == invoiceId, cancellationToken);

            if (submission is null)
            {
                throw new SubmissionNotResubmittableException("NotSubmitted");
            }

            if (submission.State != SubmissionState.DeadLettered)
            {
                throw new SubmissionNotResubmittableException(submission.State.ToString());
            }

            var maxResubmits = _resubmitOptionsAccessor.Value.MaxResubmits;
            if (submission.ResubmitCount >= maxResubmits)
            {
                throw new SubmissionMaxResubmitsExceededException(maxResubmits);
            }

            var priorAttempts = submission.AttemptCount;
            var priorErrorCode = string.IsNullOrWhiteSpace(submission.LastErrorCode)
                ? "none"
                : (submission.LastErrorCode.Length <= 128 ? submission.LastErrorCode : submission.LastErrorCode[..128]);

            // 3. Re-queue the SAME submission row (preserving Id = gateway Idempotency-Key).
            submission.RequeueFromDeadLetter(actorUserId, now);
            await _dbContext.SaveChangesAsync(cancellationToken);

            // 4. Write atomic audit entry last before commit (ADR 0010 §5.3).
            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: currentTenantId.Value,
                EntityType: "Invoice",
                EntityId: invoiceId.ToString(),
                Action: "InvoiceSubmissionResubmitted",
                Details: $"SubmissionId={submission.Id};ResubmitCount={submission.ResubmitCount};PriorAttempts={priorAttempts};PreviousErrorCode={priorErrorCode};ActorUserId={actorUserId}",
                Timestamp: now), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);

            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitted(activity, submission.ResubmitCount);
            LogSubmissionResubmitted(_logger, submission.Id, invoiceId, currentTenantId.Value, submission.ResubmitCount, null);

            return new SubmissionResubmitResultDto(
                submission.Id,
                invoiceId,
                submission.State.ToString(),
                submission.ResubmitCount,
                now,
                actorUserId);
        }
        catch (SubmissionInvoiceNotFoundException ex)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitRejected(activity, ex.Code);
            throw;
        }
        catch (SubmissionNotResubmittableException ex)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitRejected(activity, ex.Code);
            throw;
        }
        catch (SubmissionMaxResubmitsExceededException ex)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitRejected(activity, ex.Code);
            throw;
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            TunisiaEInvoicingTelemetry.RecordSubmissionResubmitRejected(activity, "server.internal_error");
            throw;
        }
    }

    public async Task<SubmissionStatusDto?> GetStatusAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        // Tenant-scoped by SubmissionDbContext global query filter; never bypasses query filters.
        var row = await _dbContext.Submissions
            .AsNoTracking()
            .Where(s => s.InvoiceId == invoiceId)
            .Select(s => new SubmissionStatusDto(
                s.Id,
                s.InvoiceId,
                s.State.ToString(),
                s.AttemptCount,
                s.NextAttemptAt,
                s.LeaseExpiresAt,
                s.LastErrorCode,
                s.CreatedAt,
                s.UpdatedAt,
                s.ResubmitCount,
                s.LastResubmittedAt,
                s.LastResubmittedByUserId))
            .FirstOrDefaultAsync(cancellationToken);

        return row;
    }

    private async Task LockSubmissionRowForUpdateAsync(
        Guid tenantId,
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        var currentTx = _dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Cannot lock submission row outside an active transaction.");

        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = currentTx.GetDbTransaction();
        cmd.CommandText = "SELECT id FROM submission.submissions WHERE tenant_id = @tenantId AND invoice_id = @invoiceId FOR UPDATE;";

        var pTenant = cmd.CreateParameter();
        pTenant.ParameterName = "@tenantId";
        pTenant.Value = tenantId;
        cmd.Parameters.Add(pTenant);

        var pInvoice = cmd.CreateParameter();
        pInvoice.ParameterName = "@invoiceId";
        pInvoice.Value = invoiceId;
        cmd.Parameters.Add(pInvoice);

        await cmd.ExecuteScalarAsync(cancellationToken);
    }
}
