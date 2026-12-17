namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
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

    private readonly SubmissionDbContext _dbContext;
    private readonly IInvoiceSubmissionStateService _invoiceStateService;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<SubmissionService> _logger;

    public SubmissionService(
        SubmissionDbContext dbContext,
        IInvoiceSubmissionStateService invoiceStateService,
        IAuditLogWriter auditLogWriter,
        IUnitOfWork unitOfWork,
        ITenantContext tenantContext,
        TimeProvider timeProvider,
        ILogger<SubmissionService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _invoiceStateService = invoiceStateService ?? throw new ArgumentNullException(nameof(invoiceStateService));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
                s.UpdatedAt))
            .FirstOrDefaultAsync(cancellationToken);

        return row;
    }
}
