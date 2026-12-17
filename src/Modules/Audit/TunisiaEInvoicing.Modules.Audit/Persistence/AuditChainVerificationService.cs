namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using System;
using System.Data;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;

internal sealed class AuditChainVerificationService : IAuditChainVerificationService
{
    private readonly AuditDbContext _dbContext;
    private readonly ITenantContext _tenantContext;

    public AuditChainVerificationService(AuditDbContext dbContext, ITenantContext tenantContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
    }

    public async Task<AuditChainVerificationResult> VerifyCurrentTenantAsync(CancellationToken cancellationToken = default)
    {
        using var activity = TunisiaEInvoicingTelemetry.StartAuditChainVerify();

        // Fail-closed tenant resolution before executing any EF Core query.
        var tenantId = _tenantContext.CurrentTenantId.Value;

        AuditChainVerificationResult result;
        if (_dbContext.Database.CurrentTransaction is null && _dbContext.Database.IsRelational())
        {
            await using var tx = await _dbContext.Database.BeginTransactionAsync(
                IsolationLevel.RepeatableRead,
                cancellationToken);
            await _dbContext.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY;", cancellationToken);

            result = await VerifyInCurrentSnapshotAsync(tenantId, cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        else
        {
            result = await VerifyInCurrentSnapshotAsync(tenantId, cancellationToken);
        }

        TunisiaEInvoicingTelemetry.RecordAuditChainVerified(activity, result.IsValid, result.FailureReason);
        return result;
    }

    private async Task<AuditChainVerificationResult> VerifyInCurrentSnapshotAsync(
        Guid tenantId,
        CancellationToken cancellationToken)
    {
        long count = 0;
        long? firstSeq = null;
        long? lastSeq = null;
        string? lastHash = null;
        var expectedSeq = 1L;
        var expectedPrevHash = AuditHashCalculator.GenesisHash;

        var rows = _dbContext.AuditLogs
            .AsNoTracking()
            .OrderBy(x => x.SequenceNumber)
            .ThenBy(x => x.CreatedAt)
            .ThenBy(x => x.Id)
            .AsAsyncEnumerable();

        await foreach (var row in rows.WithCancellation(cancellationToken))
        {
            count++;
            firstSeq ??= row.SequenceNumber;

            if (row.SequenceNumber != expectedSeq)
            {
                return new AuditChainVerificationResult(
                    TenantId: tenantId,
                    IsValid: false,
                    EntryCount: count,
                    FirstSequenceNumber: firstSeq,
                    LastSequenceNumber: lastSeq,
                    HeadHash: lastHash,
                    BrokenSequenceNumber: row.SequenceNumber,
                    FailureReason: "sequence_gap_or_mismatch");
            }

            if (!string.Equals(row.PreviousHash, expectedPrevHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    TenantId: tenantId,
                    IsValid: false,
                    EntryCount: count,
                    FirstSequenceNumber: firstSeq,
                    LastSequenceNumber: lastSeq,
                    HeadHash: lastHash,
                    BrokenSequenceNumber: row.SequenceNumber,
                    FailureReason: "previous_hash_mismatch");
            }

            var recomputedHash = AuditHashCalculator.ComputeEntryHash(
                row.TenantId,
                row.SequenceNumber,
                row.Id,
                row.CreatedAt,
                row.EntityType,
                row.EntityId,
                row.Action,
                row.Details,
                row.PreviousHash);

            if (!string.Equals(row.EntryHash, recomputedHash, StringComparison.Ordinal))
            {
                return new AuditChainVerificationResult(
                    TenantId: tenantId,
                    IsValid: false,
                    EntryCount: count,
                    FirstSequenceNumber: firstSeq,
                    LastSequenceNumber: lastSeq,
                    HeadHash: lastHash,
                    BrokenSequenceNumber: row.SequenceNumber,
                    FailureReason: "entry_hash_mismatch");
            }

            lastSeq = row.SequenceNumber;
            lastHash = row.EntryHash;
            expectedSeq++;
            expectedPrevHash = row.EntryHash;
        }

        var head = await _dbContext.AuditChainHeads
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);

        if (count == 0)
        {
            if (head is not null && (head.LastSequenceNumber != 0 || !string.Equals(head.LastEntryHash, AuditHashCalculator.GenesisHash, StringComparison.Ordinal)))
            {
                return new AuditChainVerificationResult(
                    TenantId: tenantId,
                    IsValid: false,
                    EntryCount: 0,
                    FirstSequenceNumber: null,
                    LastSequenceNumber: null,
                    HeadHash: null,
                    BrokenSequenceNumber: head.LastSequenceNumber,
                    FailureReason: "chain_head_mismatch");
            }

            return new AuditChainVerificationResult(
                TenantId: tenantId,
                IsValid: true,
                EntryCount: 0,
                FirstSequenceNumber: null,
                LastSequenceNumber: null,
                HeadHash: null,
                BrokenSequenceNumber: null,
                FailureReason: null);
        }

        if (head is null ||
            head.LastSequenceNumber != lastSeq ||
            !string.Equals(head.LastEntryHash, lastHash, StringComparison.Ordinal))
        {
            return new AuditChainVerificationResult(
                TenantId: tenantId,
                IsValid: false,
                EntryCount: count,
                FirstSequenceNumber: firstSeq,
                LastSequenceNumber: lastSeq,
                HeadHash: lastHash,
                BrokenSequenceNumber: lastSeq,
                FailureReason: "chain_head_mismatch");
        }

        return new AuditChainVerificationResult(
            TenantId: tenantId,
            IsValid: true,
            EntryCount: count,
            FirstSequenceNumber: firstSeq,
            LastSequenceNumber: lastSeq,
            HeadHash: lastHash,
            BrokenSequenceNumber: null,
            FailureReason: null);
    }
}
