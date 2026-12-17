namespace TunisiaEInvoicing.Api.Security;

using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

internal static class ApiRateLimitingPolicyNames
{
    public const string Login = "LoginPolicy";
    public const string Expensive = "ExpensiveEndpointPolicy";
}

internal sealed class ApiRateLimitingOptions
{
    public const string SectionName = "RateLimiting";

    public LoginLimiterSettings Login { get; set; } = new();
    public SlidingWindowLimiterSettings Global { get; set; } = new();
    public SlidingWindowLimiterSettings Expensive { get; set; } = new();

    internal sealed class LoginLimiterSettings
    {
        public int PermitLimit { get; set; } = 10;
        public int WindowSeconds { get; set; } = 60;
        public int SegmentsPerWindow { get; set; } = 6;
        public int ConcurrencyLimit { get; set; } = 3;
    }

    internal sealed class SlidingWindowLimiterSettings
    {
        public int PermitLimit { get; set; } = 120;
        public int WindowSeconds { get; set; } = 60;
        public int SegmentsPerWindow { get; set; } = 6;
        public int QueueLimit { get; set; }
    }
}

internal sealed class ValidateApiRateLimitingOptions : IValidateOptions<ApiRateLimitingOptions>
{
    public ValidateOptionsResult Validate(string? name, ApiRateLimitingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var errors = new List<string>();

        ValidateWindow(options.Login.PermitLimit, options.Login.WindowSeconds, options.Login.SegmentsPerWindow, 0, "Login", errors);
        if (options.Login.ConcurrencyLimit <= 0)
        {
            errors.Add("RateLimiting:Login:ConcurrencyLimit must be greater than 0.");
        }

        ValidateWindow(options.Global.PermitLimit, options.Global.WindowSeconds, options.Global.SegmentsPerWindow, options.Global.QueueLimit, "Global", errors);
        ValidateWindow(options.Expensive.PermitLimit, options.Expensive.WindowSeconds, options.Expensive.SegmentsPerWindow, options.Expensive.QueueLimit, "Expensive", errors);

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    private static void ValidateWindow(
        int permitLimit,
        int windowSeconds,
        int segmentsPerWindow,
        int queueLimit,
        string section,
        List<string> errors)
    {
        if (permitLimit <= 0)
        {
            errors.Add($"RateLimiting:{section}:PermitLimit must be greater than 0.");
        }

        if (windowSeconds <= 0)
        {
            errors.Add($"RateLimiting:{section}:WindowSeconds must be greater than 0.");
        }

        if (segmentsPerWindow <= 0)
        {
            errors.Add($"RateLimiting:{section}:SegmentsPerWindow must be greater than 0.");
        }

        if (queueLimit < 0)
        {
            errors.Add($"RateLimiting:{section}:QueueLimit must be >= 0.");
        }
    }
}
