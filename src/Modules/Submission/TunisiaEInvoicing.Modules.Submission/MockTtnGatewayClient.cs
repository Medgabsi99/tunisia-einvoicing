namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

internal enum GatewayOutcomeKind
{
    Accepted200 = 1,
    Rejected422 = 2,
    Transient = 3,
    DeadLetter = 4
}

internal sealed record GatewaySubmitOutcome(
    GatewayOutcomeKind Kind,
    string? ErrorCode,
    TimeSpan? RetryAfter,
    string? RegistrationReference,
    string? DocumentSha256,
    string? RegisteredAtRaw,
    string? Receipt);

internal interface IMockTtnGatewayClient
{
    Task<GatewaySubmitOutcome> SubmitAsync(
        Guid submissionId,
        byte[] signedXmlBytes,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Typed <see cref="HttpClient"/> wrapper for calling the Mock TTN Gateway (<c>POST /mock-ttn/v0/invoices</c>).
/// Reads endpoint and API key environment variable name strictly from configuration (never from request input).
/// Enforces strict Part A2 HTTP status/payload classification, per-attempt timeout, response size cap (64 KiB),
/// no redirects, HTTP-date + delta-seconds Retry-After parsing, and safe error code validation.
/// </summary>
internal sealed partial class MockTtnGatewayClient : IMockTtnGatewayClient
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<SubmissionGatewayOptions> _optionsAccessor;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, string?> _environmentVariableResolver;

    public MockTtnGatewayClient(
        HttpClient httpClient,
        IOptions<SubmissionGatewayOptions> optionsAccessor,
        TimeProvider timeProvider)
        : this(httpClient, optionsAccessor, timeProvider, Environment.GetEnvironmentVariable)
    {
    }

    internal MockTtnGatewayClient(
        HttpClient httpClient,
        IOptions<SubmissionGatewayOptions> optionsAccessor,
        TimeProvider timeProvider,
        Func<string, string?> environmentVariableResolver)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _optionsAccessor = optionsAccessor ?? throw new ArgumentNullException(nameof(optionsAccessor));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _environmentVariableResolver = environmentVariableResolver ?? throw new ArgumentNullException(nameof(environmentVariableResolver));
    }

    [GeneratedRegex("^[a-z0-9_.]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex RejectionCodeRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeTransientCodeRegex();

    public async Task<GatewaySubmitOutcome> SubmitAsync(
        Guid submissionId,
        byte[] signedXmlBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(signedXmlBytes);

        var options = _optionsAccessor.Value;
        var apiKey = string.IsNullOrWhiteSpace(options.ApiKeyEnvironmentVariable)
            ? null
            : _environmentVariableResolver(options.ApiKeyEnvironmentVariable.Trim());

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return DeadLetterOutcome("submission.gateway_key_missing");
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/mock-ttn/v0/invoices")
        {
            Content = new ByteArrayContent(signedXmlBytes)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/xml");
        request.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", apiKey);
        request.Headers.TryAddWithoutValidation("Idempotency-Key", submissionId.ToString("D", CultureInfo.InvariantCulture));

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(options.AttemptTimeout);

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                timeoutCts.Token);

            var statusCode = (int)response.StatusCode;

            // Auth failures never mark the invoice Rejected and are non-retryable configuration dead-letters.
            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                return DeadLetterOutcome("submission.gateway_auth_failed");
            }

            // Transient HTTP classes: 408, 425, 429, and all 5xx.
            if (response.StatusCode == HttpStatusCode.RequestTimeout ||
                statusCode == 425 ||
                response.StatusCode == HttpStatusCode.TooManyRequests ||
                (statusCode >= 500 && statusCode <= 599))
            {
                var retryAfter = ParseRetryAfter(response, _timeProvider.GetUtcNow());
                var (transientTooLarge, transientBytes) = await ReadBoundedResponseAsync(
                    response.Content,
                    options.MaxResponseBytes,
                    timeoutCts.Token);

                var safeCode = !transientTooLarge
                    ? TryExtractTransientErrorCode(transientBytes) ?? $"submission.gateway_http_{statusCode}"
                    : $"submission.gateway_http_{statusCode}";

                return new GatewaySubmitOutcome(
                    GatewayOutcomeKind.Transient,
                    safeCode,
                    retryAfter,
                    null,
                    null,
                    null,
                    null);
            }

            // Non-retryable 3xx (redirects prohibited) and all other 4xx except 422 (handled below) -> protocol dead-letter.
            if (response.StatusCode != HttpStatusCode.OK &&
                response.StatusCode != HttpStatusCode.UnprocessableEntity)
            {
                return DeadLetterOutcome("submission.gateway_protocol_error");
            }

            var (tooLarge, bodyBytes) = await ReadBoundedResponseAsync(
                response.Content,
                options.MaxResponseBytes,
                timeoutCts.Token);

            if (tooLarge)
            {
                return DeadLetterOutcome("submission.response_invalid");
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                return ParseAccepted200(bodyBytes);
            }

            return ParseRejected422(bodyBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new GatewaySubmitOutcome(
                GatewayOutcomeKind.Transient,
                "submission.gateway_timeout",
                null,
                null,
                null,
                null,
                null);
        }
        catch (HttpRequestException)
        {
            return new GatewaySubmitOutcome(
                GatewayOutcomeKind.Transient,
                "submission.gateway_unavailable",
                null,
                null,
                null,
                null,
                null);
        }
    }

    private static GatewaySubmitOutcome ParseAccepted200(byte[] bodyBytes)
    {
        if (bodyBytes.Length == 0)
        {
            return DeadLetterOutcome("submission.response_invalid");
        }

        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return DeadLetterOutcome("submission.response_invalid");
            }

            if (!TryGetNonWhitespaceString(doc.RootElement, "registrationReference", out var regRef) ||
                !TryGetNonWhitespaceString(doc.RootElement, "documentSha256", out var docSha) ||
                !TryGetNonWhitespaceString(doc.RootElement, "registeredAt", out var regAt) ||
                !TryGetNonWhitespaceString(doc.RootElement, "receipt", out var receipt))
            {
                return DeadLetterOutcome("submission.response_invalid");
            }

            return new GatewaySubmitOutcome(
                GatewayOutcomeKind.Accepted200,
                null,
                null,
                regRef,
                docSha,
                regAt,
                receipt);
        }
        catch (JsonException)
        {
            return DeadLetterOutcome("submission.response_invalid");
        }
    }

    private static GatewaySubmitOutcome ParseRejected422(byte[] bodyBytes)
    {
        if (bodyBytes.Length == 0)
        {
            return DeadLetterOutcome("submission.response_invalid");
        }

        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("code", out var codeProp) ||
                codeProp.ValueKind != JsonValueKind.String)
            {
                return DeadLetterOutcome("submission.response_invalid");
            }

            var code = codeProp.GetString();
            if (string.IsNullOrEmpty(code) || !RejectionCodeRegex().IsMatch(code))
            {
                return DeadLetterOutcome("submission.response_invalid");
            }

            return new GatewaySubmitOutcome(
                GatewayOutcomeKind.Rejected422,
                code,
                null,
                null,
                null,
                null,
                null);
        }
        catch (JsonException)
        {
            return DeadLetterOutcome("submission.response_invalid");
        }
    }

    private static GatewaySubmitOutcome DeadLetterOutcome(string errorCode)
        => new(
            GatewayOutcomeKind.DeadLetter,
            errorCode,
            null,
            null,
            null,
            null,
            null);

    private static bool TryGetNonWhitespaceString(JsonElement obj, string propertyName, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(propertyName, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var candidate = prop.GetString();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return false;
        }

        value = candidate;
        return true;
    }

    private static string? TryExtractTransientErrorCode(byte[] bodyBytes)
    {
        if (bodyBytes.Length == 0)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(bodyBytes);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("code", out var codeProp) &&
                codeProp.ValueKind == JsonValueKind.String)
            {
                var candidate = codeProp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(candidate) && SafeTransientCodeRegex().IsMatch(candidate))
                {
                    return candidate;
                }
            }
        }
        catch (JsonException)
        {
            // Ignore unparseable error bodies and fall back to status code token.
        }

        return null;
    }

    internal static TimeSpan? ParseRetryAfter(HttpResponseMessage response, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(response);

        var header = response.Headers.RetryAfter;
        if (header is null)
        {
            return null;
        }

        if (header.Delta is { } delta)
        {
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        if (header.Date is { } date)
        {
            var dateDelta = date - now;
            return dateDelta > TimeSpan.Zero ? dateDelta : TimeSpan.Zero;
        }

        return null;
    }

    private static async Task<(bool TooLarge, byte[] Bytes)> ReadBoundedResponseAsync(
        HttpContent content,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is { } contentLength && contentLength > maxBytes)
        {
            return (true, []);
        }

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        var total = 0;

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > maxBytes)
            {
                return (true, []);
            }

            ms.Write(buffer, 0, read);
        }

        return (false, ms.ToArray());
    }
}
