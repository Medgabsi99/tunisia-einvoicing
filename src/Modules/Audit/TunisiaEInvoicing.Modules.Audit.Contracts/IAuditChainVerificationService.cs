namespace TunisiaEInvoicing.Modules.Audit.Contracts;

/// <summary>
/// Result of verifying the per-tenant SHA-256 audit log hash chain for the authenticated tenant.
/// </summary>
public sealed record AuditChainVerificationResult(
    Guid TenantId,
    bool IsValid,
    long EntryCount,
    long? FirstSequenceNumber,
    long? LastSequenceNumber,
    string? HeadHash,
    long? BrokenSequenceNumber,
    string? FailureReason);

/// <summary>
/// Public contract for recomputing and verifying the per-tenant audit hash chain (ADR 0010).
/// </summary>
public interface IAuditChainVerificationService
{
    Task<AuditChainVerificationResult> VerifyCurrentTenantAsync(CancellationToken cancellationToken = default);
}
