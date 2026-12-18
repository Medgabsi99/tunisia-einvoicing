namespace TunisiaEInvoicing.Modules.Submission.Persistence;

using System;
using TunisiaEInvoicing.Modules.Submission.Contracts;

internal sealed class SubmissionRecord
{
    public Guid Id { get; private set; }
    public Guid TenantId { get; private set; }
    public Guid InvoiceId { get; private set; }
    public SubmissionState State { get; private set; }
    public int AttemptCount { get; private set; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public DateTimeOffset? LeaseExpiresAt { get; private set; }
    public Guid? ClaimToken { get; private set; }
    public string? LastErrorCode { get; private set; }
    public int ResubmitCount { get; private set; }
    public DateTimeOffset? LastResubmittedAt { get; private set; }
    public Guid? LastResubmittedByUserId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private SubmissionRecord() { }

    public static SubmissionRecord CreatePending(Guid tenantId, Guid invoiceId, DateTimeOffset now)
    {
        if (tenantId == Guid.Empty) throw new ArgumentException("Tenant ID is required.", nameof(tenantId));
        if (invoiceId == Guid.Empty) throw new ArgumentException("Invoice ID is required.", nameof(invoiceId));

        return new SubmissionRecord
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            InvoiceId = invoiceId,
            State = SubmissionState.Pending,
            AttemptCount = 0,
            NextAttemptAt = now,
            LeaseExpiresAt = null,
            ClaimToken = null,
            LastErrorCode = null,
            ResubmitCount = 0,
            LastResubmittedAt = null,
            LastResubmittedByUserId = null,
            CreatedAt = now,
            UpdatedAt = now
        };
    }

    public void MarkSucceeded(DateTimeOffset now)
    {
        State = SubmissionState.Succeeded;
        LeaseExpiresAt = null;
        ClaimToken = null;
        LastErrorCode = null;
        UpdatedAt = now;
    }

    public void MarkRejected(string rejectionCode, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rejectionCode);
        State = SubmissionState.Rejected;
        LeaseExpiresAt = null;
        ClaimToken = null;
        LastErrorCode = TruncateCode(rejectionCode);
        UpdatedAt = now;
    }

    public void ScheduleRetry(int attemptCount, DateTimeOffset nextAttemptAt, string errorCode, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentOutOfRangeException.ThrowIfLessThan(attemptCount, 1);

        State = SubmissionState.Pending;
        AttemptCount = attemptCount;
        NextAttemptAt = nextAttemptAt;
        LeaseExpiresAt = null;
        ClaimToken = null;
        LastErrorCode = TruncateCode(errorCode);
        UpdatedAt = now;
    }

    public void MarkDeadLettered(int attemptCount, string errorCode, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ArgumentOutOfRangeException.ThrowIfNegative(attemptCount);

        State = SubmissionState.DeadLettered;
        AttemptCount = attemptCount;
        LeaseExpiresAt = null;
        ClaimToken = null;
        LastErrorCode = TruncateCode(errorCode);
        UpdatedAt = now;
    }

    public void RequeueFromDeadLetter(Guid actorUserId, DateTimeOffset now)
    {
        if (actorUserId == Guid.Empty)
        {
            throw new ArgumentException("Actor user ID is required.", nameof(actorUserId));
        }

        if (State != SubmissionState.DeadLettered)
        {
            throw new InvalidOperationException($"Submission cannot be resubmitted in '{State}' state.");
        }

        // Preserve Id (reused as gateway Idempotency-Key) and append-only attempt history in audit_logs.
        State = SubmissionState.Pending;
        AttemptCount = 0;
        NextAttemptAt = now;
        LeaseExpiresAt = null;
        ClaimToken = null;
        LastErrorCode = null;
        ResubmitCount++;
        LastResubmittedAt = now;
        LastResubmittedByUserId = actorUserId;
        UpdatedAt = now;
    }

    private static string TruncateCode(string code)
        => code.Length <= 128 ? code : code[..128];
}
