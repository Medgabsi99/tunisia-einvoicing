namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

internal sealed class TenantProfileService : ITenantProfileService
{
    private static readonly Action<ILogger, Guid, Exception?> LogProfileCreated =
        LoggerMessage.Define<Guid>(
            LogLevel.Information,
            new EventId(211, "TenantProfileCreated"),
            "Created supplier profile for tenant {TenantId}");

    private static readonly Action<ILogger, Guid, Exception?> LogProfileUpdated =
        LoggerMessage.Define<Guid>(
            LogLevel.Information,
            new EventId(212, "TenantProfileUpdated"),
            "Updated supplier profile for tenant {TenantId}");

    private readonly InvoicingDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMatriculeFiscalValidator _matriculeValidator;
    private readonly ISystemClock _clock;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<TenantProfileService> _logger;

    public TenantProfileService(
        InvoicingDbContext dbContext,
        IUnitOfWork unitOfWork,
        IMatriculeFiscalValidator matriculeValidator,
        ISystemClock clock,
        IAuditLogWriter auditLogWriter,
        ITenantContext tenantContext,
        ILogger<TenantProfileService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _matriculeValidator = matriculeValidator ?? throw new ArgumentNullException(nameof(matriculeValidator));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<TenantProfileContractDto?> GetCurrentAsync(CancellationToken cancellationToken = default)
    {
        _ = _tenantContext.CurrentTenantId;

        return await _dbContext.TenantProfiles
            .AsNoTracking()
            .Select(p => new TenantProfileContractDto(
                p.TenantId.Value,
                p.LegalName,
                p.MatriculeFiscal,
                p.Address,
                p.CreatedAt,
                p.UpdatedAt,
                EF.Property<uint>(p, "xmin")))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<UpsertTenantProfileResult> UpsertCurrentAsync(
        UpsertTenantProfileCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var mfValidation = _matriculeValidator.Validate(command.MatriculeFiscal);
        if (!mfValidation.IsValid)
        {
            throw new InvoiceValidationException([$"Tenant Matricule Fiscal is invalid: {mfValidation.Error}"]);
        }

        var normalizedName = command.LegalName.Trim();
        var normalizedMf = mfValidation.CanonicalValue!;
        var normalizedAddress = command.Address.Trim();
        var tenantId = _tenantContext.CurrentTenantId;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            // Lock existing row with FOR UPDATE before checking If-Match and matricule_locked rule,
            // serializing updates against concurrent IssueInvoiceAsync (FOR SHARE) transactions.
            await LockTenantProfileForUpdateAsync(tenantId, cancellationToken);

            var existing = await _dbContext.TenantProfiles
                .FirstOrDefaultAsync(p => p.TenantId == tenantId, cancellationToken);

            var now = _clock.UtcNow;

            if (existing is null)
            {
                if (command.ExpectedVersion.HasValue)
                {
                    throw new DraftConcurrencyException("Tenant supplier profile does not exist for the supplied If-Match ETag.");
                }

                var createdProfile = new TenantProfile(
                    tenantId,
                    normalizedName,
                    normalizedMf,
                    normalizedAddress,
                    now);

                _dbContext.TenantProfiles.Add(createdProfile);
                await _dbContext.SaveChangesAsync(cancellationToken);

                await _auditLogWriter.WriteAsync(new AuditEntry(
                    Id: Guid.NewGuid(),
                    TenantId: tenantId.Value,
                    EntityType: "TenantProfile",
                    EntityId: tenantId.Value.ToString(),
                    Action: "TenantProfileCreated",
                    Details: $"TenantProfile created for tenant {tenantId.Value}",
                    Timestamp: now), cancellationToken);

                await _unitOfWork.CommitAsync(cancellationToken);

                var createdXmin = _dbContext.Entry(createdProfile).Property<uint>("xmin").CurrentValue;
                LogProfileCreated(_logger, tenantId.Value, null);

                return new UpsertTenantProfileResult(
                    new TenantProfileContractDto(
                        createdProfile.TenantId.Value,
                        createdProfile.LegalName,
                        createdProfile.MatriculeFiscal,
                        createdProfile.Address,
                        createdProfile.CreatedAt,
                        createdProfile.UpdatedAt,
                        createdXmin),
                    Created: true);
            }

            if (!command.ExpectedVersion.HasValue)
            {
                throw new TenantProfilePreconditionRequiredException();
            }

            var currentXmin = _dbContext.Entry(existing).Property<uint>("xmin").CurrentValue;
            if (currentXmin != command.ExpectedVersion.Value)
            {
                throw new DraftConcurrencyException($"Tenant profile for '{tenantId.Value}' was concurrently modified.");
            }

            if (!string.Equals(existing.MatriculeFiscal, normalizedMf, StringComparison.OrdinalIgnoreCase))
            {
                var hasIssuedDocument = await _dbContext.Invoices
                    .AsNoTracking()
                    .AnyAsync(i => i.Status != InvoiceStatus.Draft, cancellationToken);

                if (hasIssuedDocument)
                {
                    throw new TenantMatriculeLockedException();
                }
            }

            _dbContext.Entry(existing).Property<uint>("xmin").OriginalValue = command.ExpectedVersion.Value;
            existing.Update(normalizedName, normalizedMf, normalizedAddress, now);
            _dbContext.Entry(existing).Property(p => p.UpdatedAt).IsModified = true;

            await _dbContext.SaveChangesAsync(cancellationToken);

            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: tenantId.Value,
                EntityType: "TenantProfile",
                EntityId: tenantId.Value.ToString(),
                Action: "TenantProfileUpdated",
                Details: $"TenantProfile updated for tenant {tenantId.Value}",
                Timestamp: now), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);

            var updatedXmin = _dbContext.Entry(existing).Property<uint>("xmin").CurrentValue;
            LogProfileUpdated(_logger, tenantId.Value, null);

            return new UpsertTenantProfileResult(
                new TenantProfileContractDto(
                    existing.TenantId.Value,
                    existing.LegalName,
                    existing.MatriculeFiscal,
                    existing.Address,
                    existing.CreatedAt,
                    existing.UpdatedAt,
                    updatedXmin),
                Created: false);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw new DraftConcurrencyException($"Tenant profile for '{tenantId.Value}' was concurrently modified.");
        }
        catch (DbUpdateException dbEx) when (dbEx.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw new TenantProfileConflictException();
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private async Task LockTenantProfileForUpdateAsync(TenantId tenantId, CancellationToken cancellationToken)
    {
        var currentTx = _dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Cannot lock tenant profile outside an active transaction.");

        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = currentTx.GetDbTransaction();
        cmd.CommandText = "SELECT tenant_id FROM invoicing.tenant_profiles WHERE tenant_id = @tenantId FOR UPDATE;";
        var param = cmd.CreateParameter();
        param.ParameterName = "@tenantId";
        param.Value = tenantId.Value;
        cmd.Parameters.Add(param);
        await cmd.ExecuteScalarAsync(cancellationToken);
    }
}
