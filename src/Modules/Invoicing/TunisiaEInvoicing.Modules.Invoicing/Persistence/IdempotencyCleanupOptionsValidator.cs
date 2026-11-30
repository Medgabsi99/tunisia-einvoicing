namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

internal sealed class IdempotencyCleanupOptionsValidator : IValidateOptions<IdempotencyCleanupOptions>
{
    public ValidateOptionsResult Validate(string? name, IdempotencyCleanupOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        if (options.Interval <= TimeSpan.Zero)
        {
            failures.Add(
                $"'{IdempotencyCleanupOptions.SectionName}:Interval' must be a positive duration (greater than zero), got '{options.Interval}'.");
        }

        if (options.BatchSize <= 0)
        {
            failures.Add(
                $"'{IdempotencyCleanupOptions.SectionName}:BatchSize' must be a positive integer (greater than zero), got {options.BatchSize}.");
        }

        if (options.InitialDelay <= TimeSpan.Zero)
        {
            failures.Add(
                $"'{IdempotencyCleanupOptions.SectionName}:InitialDelay' must be a positive duration (greater than zero), got '{options.InitialDelay}'.");
        }

        return failures.Count > 0
            ? ValidateOptionsResult.Fail(failures)
            : ValidateOptionsResult.Success;
    }
}
