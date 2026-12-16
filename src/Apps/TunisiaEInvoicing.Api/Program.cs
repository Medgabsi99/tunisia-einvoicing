using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Serilog;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Logging;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Documents;
using TunisiaEInvoicing.Modules.Identity;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Taxation;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore.HttpLogging", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.AspNetCore.Server.Kestrel", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    .Enrich.With<SensitiveDataEnricher>()
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
        formatProvider: CultureInfo.InvariantCulture)
    .CreateLogger();

static LoggerConfiguration ConfigureHostSerilog(
    LoggerConfiguration configuration,
    IConfiguration appConfiguration,
    IServiceProvider services)
{
    return configuration
        .ReadFrom.Configuration(appConfiguration)
        .ReadFrom.Services(services)
        // Suppress framework URL/query logs (e.g. "Request starting ... GET ...?customerName=...")
        // while preserving Serilog request logging without query strings.
        .MinimumLevel.Override("Microsoft.AspNetCore.Hosting.Diagnostics", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore.HttpLogging", LogEventLevel.Warning)
        .MinimumLevel.Override("Microsoft.AspNetCore.Server.Kestrel", LogEventLevel.Warning)
        .Enrich.FromLogContext()
        .Enrich.With<SensitiveDataEnricher>()
        .WriteTo.Console(
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
            formatProvider: CultureInfo.InvariantCulture);
}

try
{
    var builder = WebApplication.CreateBuilder(args);

    // Kestrel hardening: eliminate Server header (ADR 0005)
    builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);

    builder.Host.UseSerilog(
        (context, services, configuration) => ConfigureHostSerilog(configuration, context.Configuration, services),
        preserveStaticLogger: true);

    builder.Services.TryAddSingleton<Serilog.ILogger>(sp =>
        ConfigureHostSerilog(new LoggerConfiguration(), builder.Configuration, sp).CreateLogger());

    builder.Services.AddOpenApi(ApiOpenApiConfiguration.Configure);
    builder.Services.AddProblemDetails();

    var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");

    if (string.IsNullOrWhiteSpace(connectionString))
    {
        if (!builder.Environment.IsEnvironment("Testing"))
        {
            throw new InvalidOperationException("Connection string 'DefaultConnection' is missing or empty.");
        }

        builder.Services.AddHealthChecks();
        builder.Services.AddInfrastructureShared();
    }
    else
    {
        builder.Services.AddHealthChecks()
            .AddNpgSql(connectionString, name: "database", tags: ["ready"]);
        builder.Services.AddInfrastructureShared(connectionString);
    }

    // Register modular monolith bounded contexts (ADR 0001)
    builder.Services.AddInvoicingModule(builder.Configuration);
    builder.Services.Configure<IdempotencyOptions>(
        builder.Configuration.GetSection(IdempotencyOptions.SectionName));
    builder.Services.AddTaxationModule(builder.Configuration);
    builder.Services.AddComplianceTeifModule(builder.Configuration, builder.Environment);
    builder.Services.AddSubmissionModule(builder.Configuration);
    builder.Services.AddDocumentsModule(builder.Configuration);
    builder.Services.AddAuditModule(builder.Configuration);
    builder.Services.AddIdentityModule(builder.Configuration);

    // Authentication: JwtBearer configured strictly from Identity module (ADR 0005)
    builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer();

    // Authorization: Default-deny fallback policy + role-based policies (RequireRole) mapped to the permission matrix
    builder.Services.AddAuthorization(options =>
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .Build();

        options.AddPolicy("invoice:create", policy =>
            policy.RequireRole("Admin", "Accountant"));

        options.AddPolicy("invoice:issue", policy =>
            policy.RequireRole("Admin", "Accountant"));

        options.AddPolicy("invoice:read", policy =>
            policy.RequireRole("Admin", "Accountant", "Auditor"));

        options.AddPolicy("audit:read", policy =>
            policy.RequireRole("Admin", "Auditor"));

        options.AddPolicy("user:manage", policy =>
            policy.RequireRole("Admin"));

        options.AddPolicy("auth:me", policy =>
            policy.RequireAuthenticatedUser());
    });

    // Rate Limiting on login endpoint: sliding window + concurrency limit per IP (ADR 0005, A30, A31)
    builder.Services.AddRateLimiter(options =>
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        options.OnRejected = async (context, token) =>
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.HttpContext.Response.ContentType = "application/problem+json";

            var retryAfterSeconds = 60;
            if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfterSpan))
            {
                retryAfterSeconds = Math.Max(1, (int)retryAfterSpan.TotalSeconds);
            }
            context.HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status429TooManyRequests,
                Title = "Too Many Requests",
                Detail = "Rate limit exceeded. Too many login attempts. Please try again later.",
                Instance = context.HttpContext.Request.Path,
                Type = "https://tools.ietf.org/html/rfc6585#section-4"
            };

            await context.HttpContext.Response.WriteAsync(
                System.Text.Json.JsonSerializer.Serialize(problem),
                cancellationToken: token);
        };

        options.AddPolicy("LoginPolicy", httpContext =>
        {
            var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

            return RateLimitPartition.Get(ip, _ => new TunisiaEInvoicing.Api.Security.CompositeRateLimiter(
                new SlidingWindowRateLimiter(new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 10,
                    Window = TimeSpan.FromMinutes(1),
                    SegmentsPerWindow = 6,
                    QueueLimit = 0
                }),
                new ConcurrencyLimiter(new ConcurrencyLimiterOptions
                {
                    PermitLimit = 3,
                    QueueLimit = 0
                })));
        });
    });

    builder.Services.AddHsts(options =>
    {
        // Preload is deliberately not enabled in the template; enabling preload must be a deployer decision.
        options.Preload = false;
        options.IncludeSubDomains = true;
        options.MaxAge = TimeSpan.FromDays(365);
    });

    // Configure HTTPS redirection port only when an HTTPS endpoint/port is actually configured.
    // Eliminates "Failed to determine the https port for redirect" warning on HTTP-only hosts
    // (e.g. HTTP 8080 container behind TLS proxy) without disabling redirects where HTTPS is active.
    var httpsPortString = builder.Configuration["ASPNETCORE_HTTPS_PORT"]
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORT")
        ?? (builder.Configuration["HTTPS_PORTS"] ?? Environment.GetEnvironmentVariable("HTTPS_PORTS"))
            ?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

    var urlsString = builder.Configuration["ASPNETCORE_URLS"]
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS")
        ?? string.Empty;
    var hasHttpsUrl = urlsString.Contains("https://", StringComparison.OrdinalIgnoreCase);

    var hasExplicitHttpsPort = int.TryParse(httpsPortString, NumberStyles.Integer, CultureInfo.InvariantCulture, out var httpsPort)
        && httpsPort > 0;
    if (hasExplicitHttpsPort)
    {
        builder.Services.AddHttpsRedirection(options => options.HttpsPort = httpsPort);
    }

    var app = builder.Build();

    // Fail-fast on startup: validate JWT signing key material before serving requests (ADR 0005).
    // Throws InvalidOperationException outside Development/Testing when Identity:Jwt:PrivateKeyPem is missing,
    // and logs an ephemeral-key warning when Development/Testing falls back to an in-memory key.
    _ = app.Services.GetRequiredService<ITokenService>();

    // Opt-in automatic migration execution in Development
    if (app.Environment.IsDevelopment() && string.Equals(app.Configuration["APPLY_MIGRATIONS"], "true", StringComparison.OrdinalIgnoreCase))
    {
        await using var scope = app.Services.CreateAsyncScope();
        var migrationRunners = scope.ServiceProvider.GetServices<IDbMigrationRunner>();
        foreach (var runner in migrationRunners)
        {
            await runner.MigrateAsync();
        }

        // Opt-in development user seeding (ADR 0005)
        if (string.Equals(app.Configuration["SEED_DEV_USERS"], "true", StringComparison.OrdinalIgnoreCase))
        {
            var seeders = scope.ServiceProvider.GetServices<IDevDataSeeder>();
            foreach (var seeder in seeders)
            {
                await seeder.SeedAsync();
            }
        }
    }

    // Forwarded headers MUST run first so downstream middleware (request logging, rate limiter)
    // sees the real client IP only when the request comes from an explicitly configured proxy network.
    app.UseForwardedHeaders(BuildForwardedHeadersOptions(app.Configuration));

    app.UseSerilogRequestLogging(options =>
    {
        options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();
        options.IncludeQueryInRequestPath = false;
        options.GetLevel = (httpContext, elapsed, ex) =>
            ex != null || httpContext.Response.StatusCode >= 500 ? LogEventLevel.Error : LogEventLevel.Information;
    });

    // Security headers middleware (ADR 0005)
    app.Use(async (context, next) =>
    {
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["X-Frame-Options"] = "DENY";
        context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
        context.Response.Headers["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
        await next();
    });

    app.UseExceptionHandler(exceptionHandlerApp =>
    {
        exceptionHandlerApp.Run(async context =>
        {
            var error = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            if (error is BadHttpRequestException badHttp)
            {
                var status = badHttp.StatusCode;
                var (type, title, detail, code) = status switch
                {
                    StatusCodes.Status413PayloadTooLarge => (
                        "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                        "Payload Too Large",
                        "Request body exceeds the maximum allowed size.",
                        "request.payload_too_large"),
                    StatusCodes.Status415UnsupportedMediaType => (
                        "https://tools.ietf.org/html/rfc9110#section-15.5.16",
                        "Unsupported Media Type",
                        "The request content type is not supported.",
                        "request.unsupported_media_type"),
                    _ => (
                        "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                        "Bad Request",
                        "The request payload is malformed or invalid.",
                        "request.malformed_request")
                };

                context.Response.StatusCode = status;
                context.Response.ContentType = "application/problem+json";

                var clientProblem = new ProblemDetails
                {
                    Type = type,
                    Status = status,
                    Title = title,
                    Detail = detail,
                    Instance = context.Request.Path
                };
                clientProblem.Extensions["code"] = code;

                await context.Response.WriteAsync(
                    System.Text.Json.JsonSerializer.Serialize(clientProblem),
                    context.RequestAborted);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/problem+json";

            var problem = new ProblemDetails
            {
                Type = "https://tools.ietf.org/html/rfc9110#section-15.6.1",
                Status = StatusCodes.Status500InternalServerError,
                Title = "Internal Server Error",
                Detail = "An unexpected error occurred.",
                Instance = context.Request.Path
            };
            problem.Extensions["code"] = "server.internal_error";

            await context.Response.WriteAsync(
                System.Text.Json.JsonSerializer.Serialize(problem),
                context.RequestAborted);
        });
    });

    if (!app.Environment.IsDevelopment())
    {
        app.UseHsts();
    }

    if (hasExplicitHttpsPort || hasHttpsUrl)
    {
        app.UseHttpsRedirection();
    }

    app.UseRateLimiter();
    app.UseAuthentication();
    app.UseAuthorization();

    if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
    {
        app.MapOpenApi().AllowAnonymous();
    }

    // Health check endpoints: /health/live (liveness), /health/ready (readiness), /health (detailed)
    app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
    {
        Predicate = _ => false
    }).AllowAnonymous();

    app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready")
    }).AllowAnonymous();

    app.MapHealthChecks("/health").AllowAnonymous();

    app.MapAuthEndpoints();
    app.MapTenantProfileEndpoints();
    app.MapInvoiceEndpoints();
    app.MapAuditEndpoints();
    if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
    {
        app.MapVerificationEndpoints();
    }

    app.MapGet("/", (ISystemClock clock) => Results.Ok(new
    {
        Service = "TunisiaEInvoicing.Api",
        Status = "Operational",
        TimestampUtc = clock.UtcNow
    }))
    .AllowAnonymous()
    .WithSummary("Operational service heartbeat.")
    .WithDescription("Returns the service operational status and current UTC timestamp.");

    app.Run();
}
catch (Exception ex)
{
    Log.Fatal(ex, "Application terminated unexpectedly.");
    throw;
}
finally
{
    Log.CloseAndFlush();
}

static ForwardedHeadersOptions BuildForwardedHeadersOptions(IConfiguration configuration)
{
    var options = new ForwardedHeadersOptions
    {
        ForwardedHeaders = ForwardedHeaders.XForwardedFor,
        ForwardLimit = 1
    };

    var configuredNetworks = configuration
        .GetSection("ForwardedHeaders:KnownNetworks")
        .Get<string[]>();

    if (configuredNetworks is not null)
    {
        foreach (var rawCidr in configuredNetworks)
        {
            if (string.IsNullOrWhiteSpace(rawCidr))
            {
                continue;
            }

            if (!System.Net.IPNetwork.TryParse(rawCidr.Trim(), out var network))
            {
                throw new InvalidOperationException(
                    $"Invalid CIDR entry '{rawCidr}' in configuration section 'ForwardedHeaders:KnownNetworks'.");
            }

            options.KnownIPNetworks.Add(network);
        }
    }

    return options;
}
