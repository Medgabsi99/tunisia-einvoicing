using System.Globalization;
using Serilog;
using Serilog.Events;
using TunisiaEInvoicing.Api.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Identity;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Taxation;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .Enrich.FromLogContext()
    .Enrich.With<SensitiveDataEnricher>()
    .WriteTo.Console(
        outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
        formatProvider: CultureInfo.InvariantCulture)
    .CreateBootstrapLogger();

try
{
    var builder = WebApplication.CreateBuilder(args);

    builder.Host.UseSerilog((context, services, configuration) => configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.With<SensitiveDataEnricher>()
        .WriteTo.Console(
            outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj} {Properties:j}{NewLine}{Exception}",
            formatProvider: CultureInfo.InvariantCulture));

    builder.Services.AddOpenApi();
    builder.Services.AddHealthChecks();

    // Register modular monolith bounded contexts (ADR 0001)
    builder.Services.AddInfrastructureShared();
    builder.Services.AddInvoicingModule();
    builder.Services.AddTaxationModule();
    builder.Services.AddComplianceTeifModule();
    builder.Services.AddSubmissionModule();
    builder.Services.AddAuditModule();
    builder.Services.AddIdentityModule();

    var app = builder.Build();

    app.UseSerilogRequestLogging(options =>
    {
        options.IncludeQueryInRequestPath = false;
        options.GetLevel = (httpContext, elapsed, ex) =>
            ex != null || httpContext.Response.StatusCode >= 500 ? LogEventLevel.Error : LogEventLevel.Information;
    });

    if (app.Environment.IsDevelopment())
    {
        app.MapOpenApi();
    }

    // Only enable HTTPS redirection when not running in a container without HTTPS,
    // or when an explicit HTTPS port is configured.
    // Containerized deployments typically terminate TLS at the reverse proxy/ingress and listen on HTTP 8080.
    var isRunningInContainer = string.Equals(
        Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
        "true",
        StringComparison.OrdinalIgnoreCase);

    var hasHttpsPortConfigured = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORT")) ||
                                 !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HTTPS_PORTS"));

    if (!isRunningInContainer || hasHttpsPortConfigured)
    {
        app.UseHttpsRedirection();
    }

    // Health check endpoints: /health/live (liveness), /health/ready (readiness), /health (detailed)
    app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
    {
        Predicate = _ => false
    });
    app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready")
    });
    app.MapHealthChecks("/health");

    app.MapGet("/", (ISystemClock clock) => Results.Ok(new
    {
        Service = "TunisiaEInvoicing.Api",
        Status = "Operational",
        Environment = app.Environment.EnvironmentName,
        TimestampUtc = clock.UtcNow
    }));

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
