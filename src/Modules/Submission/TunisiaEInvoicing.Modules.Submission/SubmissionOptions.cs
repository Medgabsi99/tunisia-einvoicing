namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;

internal sealed class SubmissionWorkerOptions
{
    public const string SectionName = "Submission:Worker";

    public bool Enabled { get; set; }
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);
    public int BatchSize { get; set; } = 5;
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(2);
    public int MaxAttempts { get; set; } = 6;
    public TimeSpan BackoffBase { get; set; } = TimeSpan.FromSeconds(5);
    public double BackoffFactor { get; set; } = 2.0;
    public TimeSpan BackoffMax { get; set; } = TimeSpan.FromMinutes(15);
}

internal sealed class SubmissionGatewayOptions
{
    public const string SectionName = "Submission:Gateway";

    public string BaseUrl { get; set; } = string.Empty;
    public string ApiKeyEnvironmentVariable { get; set; } = string.Empty;
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public int MaxResponseBytes { get; set; } = 65_536;
    public SubmissionReceiptVerificationOptions Receipt { get; set; } = new();
}

internal sealed class SubmissionResubmitOptions
{
    public const string SectionName = "Submission:Resubmit";

    public int MaxResubmits { get; set; } = 5;
}

internal sealed class SubmissionResubmitOptionsValidator : IValidateOptions<SubmissionResubmitOptions>
{
    public ValidateOptionsResult Validate(string? name, SubmissionResubmitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.MaxResubmits < 0 || options.MaxResubmits > 100)
        {
            return ValidateOptionsResult.Fail("Submission:Resubmit:MaxResubmits must be between 0 and 100.");
        }

        return ValidateOptionsResult.Success;
    }
}

internal sealed class SubmissionReceiptVerificationOptions
{
    public string PublicKeyPath { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public Dictionary<string, string> PinnedPublicKeyPems { get; set; } = new(StringComparer.Ordinal);
    public bool FetchKeysFromGatewayInDevelopment { get; set; }
}

internal sealed class SubmissionWorkerOptionsValidator : IValidateOptions<SubmissionWorkerOptions>
{
    private readonly NpgsqlDataSource? _dataSource;

    public SubmissionWorkerOptionsValidator(NpgsqlDataSource? dataSource = null)
    {
        _dataSource = dataSource;
    }

    public ValidateOptionsResult Validate(string? name, SubmissionWorkerOptions options)
    {
        var failures = new List<string>();

        if (options.Enabled && _dataSource is null)
        {
            failures.Add("Submission:Worker requires a registered NpgsqlDataSource (ConnectionStrings:DefaultConnection) when Enabled is true.");
        }

        if (options.PollInterval <= TimeSpan.Zero || options.PollInterval > TimeSpan.FromHours(1))
        {
            failures.Add("Submission:Worker:PollInterval must be > 0 and <= 1 hour.");
        }

        if (options.BatchSize < 1 || options.BatchSize > 100)
        {
            failures.Add("Submission:Worker:BatchSize must be between 1 and 100.");
        }

        if (options.LeaseDuration < TimeSpan.FromSeconds(5) || options.LeaseDuration > TimeSpan.FromHours(1))
        {
            failures.Add("Submission:Worker:LeaseDuration must be between 5 seconds and 1 hour.");
        }

        if (options.MaxAttempts < 1 || options.MaxAttempts > 20)
        {
            failures.Add("Submission:Worker:MaxAttempts must be between 1 and 20.");
        }

        if (options.BackoffBase < TimeSpan.FromMilliseconds(50) || options.BackoffBase > TimeSpan.FromMinutes(10))
        {
            failures.Add("Submission:Worker:BackoffBase must be between 50 ms and 10 minutes.");
        }

        if (double.IsNaN(options.BackoffFactor) || double.IsInfinity(options.BackoffFactor) || options.BackoffFactor < 1.0 || options.BackoffFactor > 10.0)
        {
            failures.Add("Submission:Worker:BackoffFactor must be between 1.0 and 10.0.");
        }

        if (options.BackoffMax < options.BackoffBase || options.BackoffMax > TimeSpan.FromHours(24))
        {
            failures.Add("Submission:Worker:BackoffMax must be >= BackoffBase and <= 24 hours.");
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }
}

internal sealed class SubmissionGatewayOptionsValidator : IValidateOptions<SubmissionGatewayOptions>
{
    private static readonly TimeSpan LeaseSafetyMargin = TimeSpan.FromSeconds(10);

    private readonly IHostEnvironment _environment;
    private readonly IOptions<SubmissionWorkerOptions> _workerOptions;
    private readonly Func<string, string?> _environmentVariableResolver;

    public SubmissionGatewayOptionsValidator(
        IHostEnvironment environment,
        IOptions<SubmissionWorkerOptions> workerOptions)
        : this(environment, workerOptions, Environment.GetEnvironmentVariable)
    {
    }

    internal SubmissionGatewayOptionsValidator(
        IHostEnvironment environment,
        IOptions<SubmissionWorkerOptions> workerOptions,
        Func<string, string?> environmentVariableResolver)
    {
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _workerOptions = workerOptions ?? throw new ArgumentNullException(nameof(workerOptions));
        _environmentVariableResolver = environmentVariableResolver ?? throw new ArgumentNullException(nameof(environmentVariableResolver));
    }

    public ValidateOptionsResult Validate(string? name, SubmissionGatewayOptions options)
    {
        var failures = new List<string>();
        var isDevOrTesting = _environment.IsDevelopment() || _environment.IsEnvironment("Testing");
        var workerOptions = _workerOptions.Value;

        if (options.AttemptTimeout < TimeSpan.FromMilliseconds(50) || options.AttemptTimeout > TimeSpan.FromMinutes(2))
        {
            failures.Add("Submission:Gateway:AttemptTimeout must be between 50 ms and 2 minutes.");
        }

        if (workerOptions.BatchSize >= 1 &&
            options.AttemptTimeout > TimeSpan.Zero &&
            workerOptions.LeaseDuration > TimeSpan.Zero &&
            (double)workerOptions.BatchSize * (options.AttemptTimeout + LeaseSafetyMargin).TotalSeconds >= workerOptions.LeaseDuration.TotalSeconds)
        {
            failures.Add("Submission:Worker:BatchSize * (Submission:Gateway:AttemptTimeout + 10s) must be strictly less than Submission:Worker:LeaseDuration.");
        }

        if (options.MaxResponseBytes < 1024 || options.MaxResponseBytes > 1_048_576)
        {
            failures.Add("Submission:Gateway:MaxResponseBytes must be between 1024 and 1048576 bytes.");
        }

        if (options.Receipt.FetchKeysFromGatewayInDevelopment && !_environment.IsDevelopment())
        {
            failures.Add("Submission:Gateway:Receipt:FetchKeysFromGatewayInDevelopment is permitted only in Development.");
        }

        if (!string.IsNullOrWhiteSpace(options.BaseUrl))
        {
            if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var baseUri) || !string.IsNullOrEmpty(baseUri.UserInfo))
            {
                failures.Add("Submission:Gateway:BaseUrl must be a valid absolute HTTP(S) URI without embedded credentials.");
            }
            else if (isDevOrTesting)
            {
                if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(baseUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                {
                    failures.Add("Submission:Gateway:BaseUrl must use http or https scheme in Development/Testing.");
                }
            }
            else if (!string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                failures.Add($"Submission:Gateway:BaseUrl must use https outside Development/Testing (environment '{_environment.EnvironmentName}').");
            }
        }
        else if (workerOptions.Enabled)
        {
            failures.Add("Submission:Gateway:BaseUrl is required when Submission:Worker:Enabled is true.");
        }

        if (workerOptions.Enabled)
        {
            if (string.IsNullOrWhiteSpace(options.ApiKeyEnvironmentVariable))
            {
                failures.Add("Submission:Gateway:ApiKeyEnvironmentVariable is required when Submission:Worker:Enabled is true.");
            }
            else
            {
                var envVarName = options.ApiKeyEnvironmentVariable.Trim();
                var resolvedValue = _environmentVariableResolver(envVarName);
                if (string.IsNullOrWhiteSpace(resolvedValue))
                {
                    failures.Add($"Submission:Gateway:ApiKeyEnvironmentVariable '{envVarName}' is not set or empty.");
                }
            }

            if (!options.Receipt.FetchKeysFromGatewayInDevelopment &&
                string.IsNullOrWhiteSpace(options.Receipt.PublicKeyPath) &&
                options.Receipt.PinnedPublicKeyPems.Count == 0)
            {
                failures.Add("Submission:Gateway:Receipt must configure pinned gateway public keys (PublicKeyPath or PinnedPublicKeyPems) when Submission:Worker:Enabled is true.");
            }

            if (!string.IsNullOrWhiteSpace(options.Receipt.PublicKeyPath) &&
                IsPemPublicKeyFile(options.Receipt.PublicKeyPath.Trim()) &&
                string.IsNullOrWhiteSpace(options.Receipt.KeyId))
            {
                failures.Add("Submission:Gateway:Receipt:KeyId is required when Submission:Gateway:Receipt:PublicKeyPath references a PEM public key file.");
            }
        }

        return failures.Count > 0 ? ValidateOptionsResult.Fail(failures) : ValidateOptionsResult.Success;
    }

    private static bool IsPemPublicKeyFile(string filePath)
    {
        if (filePath.EndsWith(".pem", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            if (File.Exists(filePath))
            {
                using var reader = File.OpenText(filePath);
                string? line;
                while ((line = reader.ReadLine()) is not null)
                {
                    var trimmed = line.TrimStart();
                    if (trimmed.Length == 0)
                    {
                        continue;
                    }

                    return trimmed.StartsWith("-----BEGIN", StringComparison.Ordinal);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Runtime loader will fail closed if unreadable; do not throw during options validation.
        }

        return false;
    }
}
