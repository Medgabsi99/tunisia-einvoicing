using System.Globalization;
using Serilog;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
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

    if (builder.Environment.IsDevelopment())
    {
        builder.Services.AddScoped<ITenantContext, DevTenantContext>();
    }

    // Register modular monolith bounded contexts (ADR 0001)
    builder.Services.AddInvoicingModule();
    builder.Services.AddTaxationModule(builder.Configuration);
    builder.Services.AddComplianceTeifModule();
    builder.Services.AddSubmissionModule();
    builder.Services.AddAuditModule(builder.Configuration);
    builder.Services.AddIdentityModule(builder.Configuration);

    var app = builder.Build();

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

    app.MapAuthEndpoints();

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
