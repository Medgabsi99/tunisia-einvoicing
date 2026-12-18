namespace TunisiaEInvoicing.Infrastructure.Shared;

using System.Diagnostics;
using System.Diagnostics.Metrics;

/// <summary>
/// Domain-level OpenTelemetry traces and metrics for key Tunisian e-invoicing lifecycle transitions.
/// Strictly emits low-cardinality tags (no invoice IDs, customer names, matricule fiscal, emails, tokens, or IPs).
/// </summary>
public static class TunisiaEInvoicingTelemetry
{
    public const string ActivitySourceName = "TunisiaEInvoicing.Domain";
    public const string MeterName = "TunisiaEInvoicing.Domain";
    public const string ServiceVersion = "1.0.0";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, ServiceVersion);
    public static readonly Meter Meter = new(MeterName, ServiceVersion);

    private static readonly Counter<long> InvoicesIssuedCounter = Meter.CreateCounter<long>(
        "einvoicing.invoices.issued",
        unit: "invoices",
        description: "Total invoices and credit notes issued.");

    private static readonly Counter<long> InvoicesSignedCounter = Meter.CreateCounter<long>(
        "einvoicing.invoices.signed",
        unit: "invoices",
        description: "Total invoice XML signing outcomes.");

    private static readonly Counter<long> InvoicesSubmittedCounter = Meter.CreateCounter<long>(
        "einvoicing.invoices.submitted",
        unit: "invoices",
        description: "Total invoices enqueued for TTN submission.");

    private static readonly Counter<long> SubmissionResubmittedCounter = Meter.CreateCounter<long>(
        "einvoicing.submission.resubmitted",
        unit: "resubmissions",
        description: "Total dead-lettered submissions manually resubmitted.");

    private static readonly Counter<long> SubmissionWorkerClaimsCounter = Meter.CreateCounter<long>(
        "einvoicing.submission.worker.claims",
        unit: "claims",
        description: "Total due submission rows claimed by the background worker.");

    private static readonly Counter<long> SubmissionAttemptsCounter = Meter.CreateCounter<long>(
        "einvoicing.submission.attempts",
        unit: "attempts",
        description: "Total TTN submission attempt outcomes processed by the worker.");

    private static readonly Counter<long> AuditChainVerificationsCounter = Meter.CreateCounter<long>(
        "einvoicing.audit.verifications",
        unit: "verifications",
        description: "Total per-tenant audit hash-chain verifications executed.");

    public static Activity? StartInvoiceIssue() =>
        ActivitySource.StartActivity("Invoice.Issue", ActivityKind.Internal);

    public static Activity? StartInvoiceSign() =>
        ActivitySource.StartActivity("Invoice.Sign", ActivityKind.Internal);

    public static Activity? StartInvoiceSubmit() =>
        ActivitySource.StartActivity("Invoice.Submit", ActivityKind.Internal);

    public static Activity? StartSubmissionResubmit() =>
        ActivitySource.StartActivity("Submission.Resubmit", ActivityKind.Internal);

    public static Activity? StartSubmissionWorkerClaim() =>
        ActivitySource.StartActivity("Submission.Worker.Claim", ActivityKind.Internal);

    public static Activity? StartSubmissionWorkerAttempt(int attemptNumber)
    {
        var activity = ActivitySource.StartActivity("Submission.Worker.Attempt", ActivityKind.Internal);
        activity?.SetTag("submission.attempt_number", attemptNumber);
        return activity;
    }

    public static Activity? StartAuditChainVerify() =>
        ActivitySource.StartActivity("Audit.Chain.Verify", ActivityKind.Internal);

    public static void RecordInvoiceIssued(Activity? activity, string documentKind)
    {
        var normalizedKind = string.IsNullOrWhiteSpace(documentKind) ? "unknown" : documentKind;
        activity?.SetTag("document.kind", normalizedKind);
        activity?.SetStatus(ActivityStatusCode.Ok);

        InvoicesIssuedCounter.Add(1, new KeyValuePair<string, object?>("document.kind", normalizedKind));
    }

    public static void RecordInvoiceSigned(Activity? activity, string signerKind)
    {
        var normalizedSigner = string.IsNullOrWhiteSpace(signerKind) ? "unknown" : signerKind;
        activity?.SetTag("invoice.sign.outcome", "signed");
        activity?.SetTag("invoice.signer.kind", normalizedSigner);
        activity?.SetStatus(ActivityStatusCode.Ok);

        InvoicesSignedCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", "signed"),
            new KeyValuePair<string, object?>("signer.kind", normalizedSigner),
            new KeyValuePair<string, object?>("error.code", "none"));
    }

    public static void RecordInvoiceSigningFailed(Activity? activity, string errorCode)
    {
        var normalizedCode = string.IsNullOrWhiteSpace(errorCode) ? "signing.failed" : errorCode;
        activity?.SetTag("invoice.sign.outcome", "failed");
        activity?.SetTag("error.code", normalizedCode);
        activity?.SetStatus(ActivityStatusCode.Error, normalizedCode);

        InvoicesSignedCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", "failed"),
            new KeyValuePair<string, object?>("signer.kind", "none"),
            new KeyValuePair<string, object?>("error.code", normalizedCode));
    }

    public static void RecordInvoiceSubmitted(Activity? activity)
    {
        activity?.SetTag("submission.outcome", "queued");
        activity?.SetStatus(ActivityStatusCode.Ok);

        InvoicesSubmittedCounter.Add(1, new KeyValuePair<string, object?>("outcome", "queued"));
    }

    public static void RecordSubmissionResubmitted(Activity? activity, int resubmitCount)
    {
        activity?.SetTag("submission.outcome", "resubmitted");
        activity?.SetTag("submission.resubmit_count", resubmitCount);
        activity?.SetStatus(ActivityStatusCode.Ok);

        SubmissionResubmittedCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", "resubmitted"),
            new KeyValuePair<string, object?>("error.code", "none"));
    }

    public static void RecordSubmissionResubmitRejected(Activity? activity, string errorCode)
    {
        var normalizedCode = string.IsNullOrWhiteSpace(errorCode) ? "submission.not_resubmittable" : errorCode;
        activity?.SetTag("submission.outcome", "rejected");
        activity?.SetTag("error.code", normalizedCode);
        activity?.SetStatus(ActivityStatusCode.Error, normalizedCode);

        SubmissionResubmittedCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", "rejected"),
            new KeyValuePair<string, object?>("error.code", normalizedCode));
    }

    public static void RecordSubmissionWorkerBatch(Activity? activity, int claimedCount, int reapedCount)
    {
        activity?.SetTag("submission.claimed.count", claimedCount);
        activity?.SetTag("submission.reaped.count", reapedCount);
        activity?.SetStatus(ActivityStatusCode.Ok);

        if (claimedCount > 0)
        {
            SubmissionWorkerClaimsCounter.Add(claimedCount);
        }

        if (reapedCount > 0)
        {
            SubmissionAttemptsCounter.Add(
                reapedCount,
                new KeyValuePair<string, object?>("outcome", "DeadLettered"),
                new KeyValuePair<string, object?>("error.code", "submission.max_attempts_exceeded"));
        }
    }

    public static void RecordSubmissionAttemptOutcome(Activity? activity, string outcome, string? errorCode = null)
    {
        var normalizedOutcome = string.IsNullOrWhiteSpace(outcome) ? "Unknown" : outcome;
        var normalizedCode = string.IsNullOrWhiteSpace(errorCode) ? "none" : errorCode;

        activity?.SetTag("submission.outcome", normalizedOutcome);
        activity?.SetTag("error.code", normalizedCode);

        if (normalizedOutcome is "DeadLettered" or "Rejected")
        {
            activity?.SetStatus(ActivityStatusCode.Error, normalizedCode);
        }
        else
        {
            activity?.SetStatus(ActivityStatusCode.Ok);
        }

        SubmissionAttemptsCounter.Add(
            1,
            new KeyValuePair<string, object?>("outcome", normalizedOutcome),
            new KeyValuePair<string, object?>("error.code", normalizedCode));
    }

    public static void RecordAuditChainVerified(Activity? activity, bool isValid, string? failureReason)
    {
        var normalizedReason = isValid || string.IsNullOrWhiteSpace(failureReason) ? "none" : failureReason;
        activity?.SetTag("audit.chain.valid", isValid);
        activity?.SetTag("audit.chain.failure_reason", normalizedReason);
        activity?.SetStatus(isValid ? ActivityStatusCode.Ok : ActivityStatusCode.Error, isValid ? null : normalizedReason);

        AuditChainVerificationsCounter.Add(
            1,
            new KeyValuePair<string, object?>("result", isValid ? "valid" : "invalid"),
            new KeyValuePair<string, object?>("failure.reason", normalizedReason));
    }
}
