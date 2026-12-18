namespace TunisiaEInvoicing.Submission.UnitTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Modules.Submission;
using Xunit;

public sealed class SubmissionOptionsAndRetryTests
{
    private sealed class TestEnv(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request, cancellationToken);
    }

    [Fact]
    public void GatewayOptionsValidator_InProduction_RejectsHttpUrl_AndRejectsDevKeyFetch()
    {
        var workerOpts = Options.Create(new SubmissionWorkerOptions { Enabled = true });
        var validator = new SubmissionGatewayOptionsValidator(
            new TestEnv("Production"),
            workerOpts,
            name => name == "MOCK_TTN_API_KEY" ? "test-key-value" : null);

        var httpResult = validator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "http://mock-ttn.internal",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            Receipt = new() { PinnedPublicKeyPems = { ["kid"] = "pem" } }
        });
        Assert.True(httpResult.Failed);

        var fetchResult = validator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "https://mock-ttn.internal",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            Receipt = new() { FetchKeysFromGatewayInDevelopment = true }
        });
        Assert.True(fetchResult.Failed);
    }

    [Fact]
    public void GatewayOptionsValidator_InProductionWithHttpsUrlAndPinnedKey_Succeeds()
    {
        var workerOpts = Options.Create(new SubmissionWorkerOptions { Enabled = true });
        var validator = new SubmissionGatewayOptionsValidator(
            new TestEnv("Production"),
            workerOpts,
            name => name == "MOCK_TTN_API_KEY" ? "test-key-value" : null);

        var valid = validator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "https://mock-ttn.internal:8443",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            Receipt = new() { PublicKeyPath = "/etc/keys/mock-ttn.json" }
        });

        Assert.True(valid.Succeeded, valid.FailureMessage);
    }

    [Fact]
    public void WorkerOptions_DefaultsToDisabled_BatchSize5_AndRequiresNpgsqlDataSourceWhenEnabled()
    {
        var defaults = new SubmissionWorkerOptions();
        Assert.False(defaults.Enabled);
        Assert.Equal(5, defaults.BatchSize);

        var validatorWithoutDataSource = new SubmissionWorkerOptionsValidator(dataSource: null);
        Assert.True(validatorWithoutDataSource.Validate(null, new SubmissionWorkerOptions { Enabled = false }).Succeeded);

        var enabledMissingDs = validatorWithoutDataSource.Validate(null, new SubmissionWorkerOptions { Enabled = true });
        Assert.True(enabledMissingDs.Failed);
        Assert.Contains("NpgsqlDataSource", enabledMissingDs.FailureMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void GatewayOptionsValidator_EnforcesBatchCapacityWithinLeaseDuration_ApiKeyResolution_AndPemKeyId()
    {
        var workerOpts = Options.Create(new SubmissionWorkerOptions
        {
            Enabled = true,
            BatchSize = 5,
            LeaseDuration = TimeSpan.FromSeconds(100) // 5 * (10 + 10) = 100 == LeaseDuration (not strictly <)
        });

        var missingVarValidator = new SubmissionGatewayOptionsValidator(
            new TestEnv("Development"),
            workerOpts,
            _ => null);

        var missingVarResult = missingVarValidator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "http://localhost:5100",
            ApiKeyEnvironmentVariable = "MY_MISSING_GATEWAY_KEY_VAR",
            AttemptTimeout = TimeSpan.FromSeconds(10),
            Receipt = new() { FetchKeysFromGatewayInDevelopment = true }
        });

        Assert.True(missingVarResult.Failed);
        Assert.Contains("MY_MISSING_GATEWAY_KEY_VAR", missingVarResult.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Submission:Worker:BatchSize", missingVarResult.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Submission:Gateway:AttemptTimeout", missingVarResult.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Submission:Worker:LeaseDuration", missingVarResult.FailureMessage, StringComparison.Ordinal);
        // Must name option names only — no numeric secrets or runtime env var values leaked here.
        Assert.DoesNotContain("100", missingVarResult.FailureMessage, StringComparison.Ordinal);

        // Large BatchSize * (AttemptTimeout + 10s) >= LeaseDuration even when AttemptTimeout + 10s < LeaseDuration
        var oversizedBatchValidator = new SubmissionGatewayOptionsValidator(
            new TestEnv("Development"),
            Options.Create(new SubmissionWorkerOptions
            {
                Enabled = true,
                BatchSize = 10,
                LeaseDuration = TimeSpan.FromMinutes(2) // 10 * (10 + 10) = 200s >= 120s
            }),
            _ => "present-secret-value");

        var oversizedBatchResult = oversizedBatchValidator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "http://localhost:5100",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            AttemptTimeout = TimeSpan.FromSeconds(10),
            Receipt = new() { FetchKeysFromGatewayInDevelopment = true }
        });
        Assert.True(oversizedBatchResult.Failed);
        Assert.Contains("Submission:Worker:BatchSize", oversizedBatchResult.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Submission:Gateway:AttemptTimeout", oversizedBatchResult.FailureMessage, StringComparison.Ordinal);
        Assert.Contains("Submission:Worker:LeaseDuration", oversizedBatchResult.FailureMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("present-secret-value", oversizedBatchResult.FailureMessage, StringComparison.Ordinal);

        // Valid strict inequality: BatchSize (5) * (AttemptTimeout (10s) + 10s) = 100s < LeaseDuration (120s)
        var validBatchValidator = new SubmissionGatewayOptionsValidator(
            new TestEnv("Development"),
            Options.Create(new SubmissionWorkerOptions
            {
                Enabled = true,
                BatchSize = 5,
                LeaseDuration = TimeSpan.FromMinutes(2)
            }),
            _ => "present-secret-value");

        var validBatchResult = validBatchValidator.Validate(null, new SubmissionGatewayOptions
        {
            BaseUrl = "http://localhost:5100",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            AttemptTimeout = TimeSpan.FromSeconds(10),
            Receipt = new() { FetchKeysFromGatewayInDevelopment = true }
        });
        Assert.True(validBatchResult.Succeeded, validBatchResult.FailureMessage);

        var pemDir = Path.Combine(Path.GetTempPath(), $"sub-opts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(pemDir);
        try
        {
            var pemPath = Path.Combine(pemDir, "gateway.pub");
            using var rsa = RSA.Create(2048);
            File.WriteAllText(pemPath, rsa.ExportSubjectPublicKeyInfoPem(), Encoding.UTF8);

            var okValidator = new SubmissionGatewayOptionsValidator(
                new TestEnv("Production"),
                Options.Create(new SubmissionWorkerOptions { Enabled = true, BatchSize = 5, LeaseDuration = TimeSpan.FromMinutes(2) }),
                name => name == "MOCK_TTN_API_KEY" ? "top-secret-value-must-not-leak" : null);

            var missingKeyId = okValidator.Validate(null, new SubmissionGatewayOptions
            {
                BaseUrl = "https://mock-ttn.internal",
                ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
                AttemptTimeout = TimeSpan.FromSeconds(10),
                Receipt = new() { PublicKeyPath = pemPath, KeyId = "" }
            });
            Assert.True(missingKeyId.Failed);
            Assert.Contains("Submission:Gateway:Receipt:KeyId is required", missingKeyId.FailureMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("top-secret-value-must-not-leak", missingKeyId.FailureMessage, StringComparison.Ordinal);

            var withKeyId = okValidator.Validate(null, new SubmissionGatewayOptions
            {
                BaseUrl = "https://mock-ttn.internal",
                ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
                AttemptTimeout = TimeSpan.FromSeconds(10),
                Receipt = new() { PublicKeyPath = pemPath, KeyId = "mock-ttn-pem-1" }
            });
            Assert.True(withKeyId.Succeeded, withKeyId.FailureMessage);
        }
        finally
        {
            if (Directory.Exists(pemDir))
            {
                Directory.Delete(pemDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ReceiptVerifier_PemFileWithoutConfiguredKeyId_FailsVerification()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"sub-verifier-pem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            using var rsa = RSA.Create(3072);
            var pemPath = Path.Combine(dir, "gateway.pem");
            File.WriteAllText(pemPath, rsa.ExportSubjectPublicKeyInfoPem(), Encoding.UTF8);

            var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
            var sha = new string('a', 64);
            var headerJson = """{"alg":"RS256","typ":"mock-ttn-receipt+v0","kid":"k-pem"}""";
            var payloadJson = JsonSerializer.Serialize(new
            {
                v = "mock-ttn-receipt-v0",
                gatewayKeyId = "k-pem",
                registrationReference = "MOCK-0123456789ABCDEF",
                documentSha256 = sha,
                registeredAt = now.ToString("O")
            });
            var headerB64 = System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(headerJson));
            var payloadB64 = System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payloadJson));
            var sig = rsa.SignData(Encoding.ASCII.GetBytes($"{headerB64}.{payloadB64}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var token = $"{headerB64}.{payloadB64}.{System.Buffers.Text.Base64Url.EncodeToString(sig)}";

            var missingKeyIdVerifier = new MockTtnReceiptVerifier(
                Options.Create(new SubmissionGatewayOptions
                {
                    Receipt = new() { PublicKeyPath = pemPath, KeyId = "" }
                }),
                new TestEnv("Production"),
                new FixedTimeProvider(now));

            var rejected = await missingKeyIdVerifier.VerifyAsync(token, sha, now.AddMinutes(-1));
            Assert.False(rejected.IsValid);
            Assert.Equal("receipt.key_unknown", rejected.FailureCode);

            var matchingKeyIdVerifier = new MockTtnReceiptVerifier(
                Options.Create(new SubmissionGatewayOptions
                {
                    Receipt = new() { PublicKeyPath = pemPath, KeyId = "k-pem" }
                }),
                new TestEnv("Production"),
                new FixedTimeProvider(now));

            var accepted = await matchingKeyIdVerifier.VerifyAsync(token, sha, now.AddMinutes(-1));
            Assert.True(accepted.IsValid, accepted.FailureCode);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void RetryPolicy_ComputesExponentialFullJitter_AndHonoursCappedRetryAfter()
    {
        var opts = new SubmissionWorkerOptions
        {
            BackoffBase = TimeSpan.FromSeconds(5),
            BackoffFactor = 2.0,
            BackoffMax = TimeSpan.FromMinutes(15)
        };

        // Attempt 1 full sample (1.0) -> 5s; Attempt 3 half sample (0.5) -> 20s * 0.5 = 10s
        Assert.Equal(TimeSpan.FromSeconds(5),
            SubmissionRetryPolicy.ComputeNextRetryDelay(1, null, opts, () => 1.0));
        Assert.Equal(TimeSpan.FromSeconds(10),
            SubmissionRetryPolicy.ComputeNextRetryDelay(3, null, opts, () => 0.5));

        // High attempt capped at 15 min
        Assert.Equal(TimeSpan.FromMinutes(15),
            SubmissionRetryPolicy.ComputeNextRetryDelay(20, null, opts, () => 1.0));

        // Retry-After honoured when jitter gives smaller value, and capped at BackoffMax
        Assert.Equal(TimeSpan.FromSeconds(3),
            SubmissionRetryPolicy.ComputeNextRetryDelay(1, TimeSpan.FromSeconds(3), opts, () => 0.1));
        Assert.Equal(TimeSpan.FromMinutes(15),
            SubmissionRetryPolicy.ComputeNextRetryDelay(1, TimeSpan.FromHours(2), opts, () => 0.0));
    }

    [Fact]
    public void GatewayClient_ParseRetryAfter_SupportsDeltaSeconds_HttpDate_AndPastDate()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        using var noHeader = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        Assert.Null(MockTtnGatewayClient.ParseRetryAfter(noHeader, now));

        using var deltaResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        deltaResponse.Headers.TryAddWithoutValidation("Retry-After", "42");
        Assert.Equal(TimeSpan.FromSeconds(42), MockTtnGatewayClient.ParseRetryAfter(deltaResponse, now));

        using var futureDateResponse = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        futureDateResponse.Headers.TryAddWithoutValidation("Retry-After", now.AddSeconds(75).ToString("r"));
        Assert.Equal(TimeSpan.FromSeconds(75), MockTtnGatewayClient.ParseRetryAfter(futureDateResponse, now));

        using var pastDateResponse = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        pastDateResponse.Headers.TryAddWithoutValidation("Retry-After", now.AddMinutes(-5).ToString("r"));
        Assert.Equal(TimeSpan.Zero, MockTtnGatewayClient.ParseRetryAfter(pastDateResponse, now));
    }

    [Theory]
    [InlineData(200, "{\"status\":\"Registered\",\"registrationReference\":\"MOCK-1\",\"documentSha256\":\"aaaa\",\"registeredAt\":\"2026-12-04T12:00:00Z\",\"receipt\":\"h.p.s\"}", null, nameof(GatewayOutcomeKind.Accepted200), null)]
    [InlineData(200, "{not-json", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.response_invalid")]
    [InlineData(200, "{\"status\":\"Registered\"}", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.response_invalid")]
    [InlineData(200, "OVERSIZED", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.response_invalid")]
    [InlineData(422, "{\"code\":\"mock_ttn.rejected_invalid_supplier\"}", null, nameof(GatewayOutcomeKind.Rejected422), "mock_ttn.rejected_invalid_supplier")]
    [InlineData(422, "{\"code\":\"INVALID-UPPERCASE!\"}", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.response_invalid")]
    [InlineData(422, "{not-json", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.response_invalid")]
    [InlineData(401, "{\"error\":\"unauthorized\"}", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_auth_failed")]
    [InlineData(403, "{\"error\":\"forbidden\"}", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_auth_failed")]
    [InlineData(302, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(400, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(404, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(405, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(413, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(415, "", null, nameof(GatewayOutcomeKind.DeadLetter), "submission.gateway_protocol_error")]
    [InlineData(408, "", null, nameof(GatewayOutcomeKind.Transient), "submission.gateway_http_408")]
    [InlineData(425, "", null, nameof(GatewayOutcomeKind.Transient), "submission.gateway_http_425")]
    [InlineData(429, "", "19", nameof(GatewayOutcomeKind.Transient), "submission.gateway_http_429")]
    [InlineData(500, "", null, nameof(GatewayOutcomeKind.Transient), "submission.gateway_http_500")]
    [InlineData(503, "{\"code\":\"mock_ttn.transient_unavailable\"}", "12", nameof(GatewayOutcomeKind.Transient), "mock_ttn.transient_unavailable")]
    public async Task GatewayClient_ClassifiesAllHttpStatusesAndBodiesCorrectly(
        int statusCode,
        string body,
        string? retryAfterHeader,
        string expectedKind,
        string? expectedCode)
    {
        var payload = body == "OVERSIZED" ? new string('x', 2048) : body;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var resp = new HttpResponseMessage((HttpStatusCode)statusCode)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            if (retryAfterHeader is not null)
            {
                resp.Headers.TryAddWithoutValidation("Retry-After", retryAfterHeader);
            }

            return Task.FromResult(resp);
        });

        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://mock-ttn.internal") };
        var client = new MockTtnGatewayClient(
            http,
            Options.Create(new SubmissionGatewayOptions
            {
                BaseUrl = "https://mock-ttn.internal",
                ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
                AttemptTimeout = TimeSpan.FromSeconds(5),
                MaxResponseBytes = 1024
            }),
            new FixedTimeProvider(new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero)),
            name => name == "MOCK_TTN_API_KEY" ? "test-api-key" : null);

        var outcome = await client.SubmitAsync(Guid.NewGuid(), "<PlaceholderTeifInvoice/>"u8.ToArray());

        Assert.Equal(Enum.Parse<GatewayOutcomeKind>(expectedKind), outcome.Kind);
        Assert.Equal(expectedCode, outcome.ErrorCode);
        if (retryAfterHeader is not null)
        {
            Assert.Equal(TimeSpan.FromSeconds(int.Parse(retryAfterHeader, System.Globalization.CultureInfo.InvariantCulture)), outcome.RetryAfter);
        }
    }

    [Fact]
    public async Task GatewayClient_TimeoutNetworkErrorAndMissingRuntimeKey_ReturnExpectedOutcomes()
    {
        var opts = Options.Create(new SubmissionGatewayOptions
        {
            BaseUrl = "https://mock-ttn.internal",
            ApiKeyEnvironmentVariable = "MOCK_TTN_API_KEY",
            AttemptTimeout = TimeSpan.FromMilliseconds(80),
            MaxResponseBytes = 1024
        });
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);

        using var missingKeyHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new InvalidOperationException("HTTP must not be called when runtime API key is missing")))
        {
            BaseAddress = new Uri("https://mock-ttn.internal")
        };
        var missingKeyClient = new MockTtnGatewayClient(missingKeyHttp, opts, new FixedTimeProvider(now), _ => null);
        var missingKeyOutcome = await missingKeyClient.SubmitAsync(Guid.NewGuid(), "<PlaceholderTeifInvoice/>"u8.ToArray());
        Assert.Equal(GatewayOutcomeKind.DeadLetter, missingKeyOutcome.Kind);
        Assert.Equal("submission.gateway_key_missing", missingKeyOutcome.ErrorCode);

        using var timeoutHttp = new HttpClient(new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }))
        {
            BaseAddress = new Uri("https://mock-ttn.internal")
        };
        var timeoutClient = new MockTtnGatewayClient(timeoutHttp, opts, new FixedTimeProvider(now), _ => "key");
        var timeoutOutcome = await timeoutClient.SubmitAsync(Guid.NewGuid(), "<PlaceholderTeifInvoice/>"u8.ToArray());
        Assert.Equal(GatewayOutcomeKind.Transient, timeoutOutcome.Kind);
        Assert.Equal("submission.gateway_timeout", timeoutOutcome.ErrorCode);

        using var networkHttp = new HttpClient(new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("connection refused")))
        {
            BaseAddress = new Uri("https://mock-ttn.internal")
        };
        var networkClient = new MockTtnGatewayClient(networkHttp, opts, new FixedTimeProvider(now), _ => "key");
        var networkOutcome = await networkClient.SubmitAsync(Guid.NewGuid(), "<PlaceholderTeifInvoice/>"u8.ToArray());
        Assert.Equal(GatewayOutcomeKind.Transient, networkOutcome.Kind);
        Assert.Equal("submission.gateway_unavailable", networkOutcome.ErrorCode);
    }

    [Fact]
    public void ResubmitOptionsValidator_EnforcesBoundsZeroToOneHundred()
    {
        var defaults = new SubmissionResubmitOptions();
        Assert.Equal(5, defaults.MaxResubmits);

        var validator = new SubmissionResubmitOptionsValidator();
        Assert.True(validator.Validate(null, new SubmissionResubmitOptions { MaxResubmits = 0 }).Succeeded);
        Assert.True(validator.Validate(null, new SubmissionResubmitOptions { MaxResubmits = 5 }).Succeeded);
        Assert.True(validator.Validate(null, new SubmissionResubmitOptions { MaxResubmits = 100 }).Succeeded);

        var belowMin = validator.Validate(null, new SubmissionResubmitOptions { MaxResubmits = -1 });
        Assert.True(belowMin.Failed);

        var aboveMax = validator.Validate(null, new SubmissionResubmitOptions { MaxResubmits = 101 });
        Assert.True(aboveMax.Failed);
    }
}
