namespace TunisiaEInvoicing.Modules.Submission;

using System;

internal static class SubmissionRetryPolicy
{
    /// <summary>
    /// Computes the next retry delay using exponential backoff with full jitter,
    /// honouring an optional server <c>Retry-After</c> hint capped at <see cref="SubmissionWorkerOptions.BackoffMax"/>.
    /// </summary>
    public static TimeSpan ComputeNextRetryDelay(
        int attemptNumber,
        TimeSpan? retryAfter,
        SubmissionWorkerOptions options,
        Func<double> sampleZeroToOne)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sampleZeroToOne);

        var exponent = Math.Max(0, attemptNumber - 1);
        var multiplier = Math.Pow(options.BackoffFactor, exponent);
        var rawSeconds = options.BackoffBase.TotalSeconds * multiplier;
        var cappedSeconds = Math.Min(options.BackoffMax.TotalSeconds, double.IsInfinity(rawSeconds) ? options.BackoffMax.TotalSeconds : rawSeconds);
        if (cappedSeconds < 0 || double.IsNaN(cappedSeconds))
        {
            cappedSeconds = options.BackoffMax.TotalSeconds;
        }

        var jitter = Math.Clamp(sampleZeroToOne(), 0.0, 1.0);
        var delay = TimeSpan.FromSeconds(cappedSeconds * jitter);

        if (retryAfter is { } hint && hint > TimeSpan.Zero)
        {
            var cappedHint = hint > options.BackoffMax ? options.BackoffMax : hint;
            if (cappedHint > delay)
            {
                delay = cappedHint;
            }
        }

        return delay > options.BackoffMax ? options.BackoffMax : delay;
    }
}
