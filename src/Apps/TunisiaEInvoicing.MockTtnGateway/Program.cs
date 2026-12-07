namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Events;

// MOCK TTN gateway host - NOT the real El Fatoora / Tunisie Tradenet protocol or trust chain.
internal sealed class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, string, Exception?> LogAuthRejected =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(7101, "MockTtnAuthRejected"),
            "Mock TTN gateway rejected request with code {Code}.");

    private static readonly Action<Microsoft.Extensions.Logging.ILogger, Guid, int, string, bool, Exception?> LogInvoiceOutcome =
        LoggerMessage.Define<Guid, int, string, bool>(
            LogLevel.Information,
            new EventId(7102, "MockTtnInvoiceProcessed"),
            "Mock TTN gateway handled idempotency key {IdempotencyKey} with status {StatusCode} code {Code} replayed {IsReplayed}.");

    public static int Main(string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "--healthcheck", StringComparison.OrdinalIgnoreCase))
        {
            return RunHealthcheckAsync().GetAwaiter().GetResult();
        }

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.HttpLogging", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.Server.Kestrel", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.With<MockTtnSensitiveDataEnricher>()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();

        try
        {
            var builder = WebApplication.CreateBuilder(args);
            builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

            builder.Host.UseSerilog(
                (context, services, configuration) => ConfigureHostSerilog(configuration, context.Configuration, services),
                preserveStaticLogger: true);

            builder.Services.TryAddSingleton<Serilog.ILogger>(sp =>
                ConfigureHostSerilog(new LoggerConfiguration(), builder.Configuration, sp).CreateLogger());

            builder.Services.Configure<MockTtnGatewayOptions>(
                builder.Configuration.GetSection(MockTtnGatewayOptions.SectionName));

            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<MockTtnSigningKeyProvider>();
            builder.Services.AddSingleton<MockTtnReceiptFactory>();
            builder.Services.AddSingleton<MockTtnInMemoryStore>();

            var app = builder.Build();

            // Force fail-closed key validation on startup before serving any traffic.
            _ = app.Services.GetRequiredService<MockTtnSigningKeyProvider>();

            app.Use(async (context, next) =>
            {
                context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                context.Response.Headers["Cache-Control"] = "no-store";
                context.Response.Headers[MockTtnProtocolConstants.ProfileHeaderName] = MockTtnProtocolConstants.ProfileHeaderValue;
                context.Response.Headers[MockTtnProtocolConstants.NoticeHeaderName] = MockTtnProtocolConstants.NoticeHeaderValue;
                await next();
            });

            app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy", profile = MockTtnProtocolConstants.ProfileHeaderValue }));

            app.MapGet("/mock-ttn/v0/keys", (MockTtnSigningKeyProvider keyProvider) =>
                Results.Json(new MockTtnJwksResponse([keyProvider.PublicJwk]), JsonOptions));

            app.MapPost("/mock-ttn/v0/invoices", HandleSubmitInvoiceAsync);

            app.Run();
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Mock TTN gateway terminated unexpectedly.");
            throw;
        }
        finally
        {
            Log.CloseAndFlush();
        }

        return 0;
    }

    private static async Task<int> RunHealthcheckAsync()
    {
        try
        {
            using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
            using var invoker = new HttpMessageInvoker(handler);
            using var request = new HttpRequestMessage(HttpMethod.Get, "http://127.0.0.1:5100/health/live");
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var response = await invoker.SendAsync(request, cts.Token);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task<IResult> HandleSubmitInvoiceAsync(
        HttpContext httpContext,
        IOptions<MockTtnGatewayOptions> optionsAccessor,
        MockTtnInMemoryStore store,
        ILogger<Program> logger)
    {
        var options = optionsAccessor.Value;

        if (!IsAuthorized(httpContext.Request, options.Auth))
        {
            LogAuthRejected(logger, "mock_ttn.unauthorized", null);
            return Results.Json(new MockTtnErrorResponse("mock_ttn.unauthorized"), JsonOptions, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!IsXmlContentType(httpContext.Request.ContentType))
        {
            return Results.Json(
                new MockTtnErrorResponse("mock_ttn.unsupported_media_type"),
                JsonOptions,
                statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        if (!httpContext.Request.Headers.TryGetValue(MockTtnProtocolConstants.IdempotencyKeyHeaderName, out var keyValues) ||
            keyValues.Count != 1 ||
            !Guid.TryParse(keyValues[0], out var parsedKey) ||
            parsedKey == Guid.Empty)
        {
            return Results.Json(
                new MockTtnErrorResponse("mock_ttn.idempotency_key_required"),
                JsonOptions,
                statusCode: StatusCodes.Status400BadRequest);
        }

        var normalizedKey = parsedKey.ToString("D", CultureInfo.InvariantCulture);

        var (tooLarge, bodyBytes) = await ReadBoundedBodyAsync(
            httpContext.Request,
            MockTtnProtocolConstants.MaxXmlBytes,
            httpContext.RequestAborted);

        if (tooLarge)
        {
            LogInvoiceOutcome(logger, parsedKey, StatusCodes.Status413PayloadTooLarge, "mock_ttn.payload_too_large", false, null);
            return Results.Json(
                new MockTtnErrorResponse("mock_ttn.payload_too_large"),
                JsonOptions,
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        ParsedMockInvoiceXml parsed;
        try
        {
            parsed = MockTtnXmlParser.Parse(bodyBytes);
        }
        catch (MockTtnXmlValidationException ex)
        {
            LogInvoiceOutcome(logger, parsedKey, ex.HttpStatusCode, ex.Code, false, null);
            return Results.Json(
                new MockTtnErrorResponse(ex.Code),
                JsonOptions,
                statusCode: ex.HttpStatusCode);
        }

        var outcome = store.Process(normalizedKey, parsed);

        if (outcome.DelayBeforeResponding)
        {
            var delayMs = Math.Clamp(options.Delay.AmbiguousTimeoutMilliseconds, 50, 120_000);
            await Task.Delay(delayMs, httpContext.RequestAborted);
        }

        if (outcome.IsReplayed)
        {
            httpContext.Response.Headers[MockTtnProtocolConstants.IdempotentReplayedHeaderName] = "true";
        }

        if (outcome.RetryAfterSeconds is int retryAfter)
        {
            httpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        }

        var logCode = outcome.ErrorResponse?.Code ?? outcome.RegisteredResponse!.RegistrationReference;
        LogInvoiceOutcome(logger, parsedKey, outcome.StatusCode, logCode, outcome.IsReplayed, null);

        return outcome.RegisteredResponse is not null
            ? Results.Json(outcome.RegisteredResponse, JsonOptions, statusCode: outcome.StatusCode)
            : Results.Json(outcome.ErrorResponse!, JsonOptions, statusCode: outcome.StatusCode);
    }

    private static bool IsAuthorized(HttpRequest request, MockTtnAuthOptions authOptions)
    {
        if (string.IsNullOrWhiteSpace(authOptions.ApiKeyEnvironmentVariable))
        {
            return false;
        }

        var expectedApiKey = Environment.GetEnvironmentVariable(authOptions.ApiKeyEnvironmentVariable.Trim());
        if (string.IsNullOrWhiteSpace(expectedApiKey))
        {
            return false;
        }

        if (!request.Headers.TryGetValue(MockTtnProtocolConstants.ApiKeyHeaderName, out var providedValues) ||
            providedValues.Count != 1)
        {
            return false;
        }

        var providedApiKey = providedValues[0];
        if (string.IsNullOrEmpty(providedApiKey))
        {
            return false;
        }

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expectedApiKey));
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedApiKey));
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }

    private static bool IsXmlContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType) ||
            !MediaTypeHeaderValue.TryParse(contentType, out var parsed))
        {
            return false;
        }

        return string.Equals(parsed.MediaType, "application/xml", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(bool TooLarge, byte[] Bytes)> ReadBoundedBodyAsync(
        HttpRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength is > 0 && request.ContentLength.Value > maxBytes)
        {
            return (true, []);
        }

        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        var total = 0;

        while (true)
        {
            var read = await request.Body.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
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

    private static LoggerConfiguration ConfigureHostSerilog(
        LoggerConfiguration configuration,
        IConfiguration appConfiguration,
        IServiceProvider services)
    {
        return configuration
            .ReadFrom.Configuration(appConfiguration)
            .ReadFrom.Services(services)
            .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.HttpLogging", LogEventLevel.Warning)
            .MinimumLevel.Override("Microsoft.AspNetCore.Server.Kestrel", LogEventLevel.Warning)
            .Enrich.FromLogContext()
            .Enrich.With<MockTtnSensitiveDataEnricher>()
            .WriteTo.Console(
                outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
                formatProvider: CultureInfo.InvariantCulture);
    }
}
