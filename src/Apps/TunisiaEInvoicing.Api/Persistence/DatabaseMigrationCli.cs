namespace TunisiaEInvoicing.Api.Persistence;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Identity;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Dedicated CLI runner (<c>--migrate</c>) executed with the owner/migration database role.
/// Runs EF Core migrations across all modules, idempotently reconciles least-privilege runtime grants,
/// and optionally executes Development data seeders before exiting cleanly without starting HTTP endpoints.
/// </summary>
public static class DatabaseMigrationCli
{
    public const string MigrateFlag = "--migrate";
    public const string RespectApplyFlag = "--respect-apply-flag";

    public static bool IsMigrateInvocation(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Contains(MigrateFlag, StringComparer.Ordinal);
    }

    /// <summary>
    /// Resolves the host environment name for <c>--migrate</c> mode from <c>ASPNETCORE_ENVIRONMENT</c>,
    /// falling back to <c>DOTNET_ENVIRONMENT</c>, falling back to <c>Production</c>.
    /// Empty, whitespace, or unknown values resolve fail-closed to <c>Production</c> (never <c>Development</c>).
    /// </summary>
    public static string ResolveEnvironmentName(string? aspNetCoreEnvironment, string? dotNetEnvironment)
    {
        var candidate = !string.IsNullOrWhiteSpace(aspNetCoreEnvironment)
            ? aspNetCoreEnvironment.Trim()
            : !string.IsNullOrWhiteSpace(dotNetEnvironment)
                ? dotNetEnvironment.Trim()
                : null;

        if (string.Equals(candidate, Environments.Development, StringComparison.OrdinalIgnoreCase))
        {
            return Environments.Development;
        }

        if (string.Equals(candidate, Environments.Staging, StringComparison.OrdinalIgnoreCase))
        {
            return Environments.Staging;
        }

        if (string.Equals(candidate, "Testing", StringComparison.OrdinalIgnoreCase))
        {
            return "Testing";
        }

        return Environments.Production;
    }

    public static async Task<int> RunAsync(
        IConfiguration configuration,
        IHostEnvironment environment,
        bool respectApplyFlag,
        Serilog.ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);

        logger.Information(
            "Starting --migrate with resolved environment {EnvironmentName}.",
            environment.EnvironmentName);

        var migrationsConnectionString = configuration.GetConnectionString("Migrations");
        if (string.IsNullOrWhiteSpace(migrationsConnectionString))
        {
            throw new InvalidOperationException(
                "Connection string 'ConnectionStrings:Migrations' is missing or empty. " +
                "Database migration mode fails closed and never falls back to 'ConnectionStrings:Runtime' or 'ConnectionStrings:DefaultConnection'.");
        }

        if (respectApplyFlag &&
            !string.Equals(configuration["APPLY_MIGRATIONS"], "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.Information(
                "APPLY_MIGRATIONS is not set to 'true'; skipping database migrations, role provisioning, and dev seeding.");
            return 0;
        }

        var runtimeRoleName = DatabaseRuntimeRoleProvisioner.ValidateRuntimeRoleName(
            configuration["RUNTIME_DB_USER"] ?? DatabaseRuntimeRoleProvisioner.DefaultRuntimeRoleName);
        var runtimePassword = configuration["RUNTIME_DB_PASSWORD"];
        if (string.IsNullOrWhiteSpace(runtimePassword))
        {
            throw new InvalidOperationException(
                "Environment/configuration key 'RUNTIME_DB_PASSWORD' is missing or empty. " +
                "Migration mode must provision the least-privilege runtime role cleanly.");
        }

        var services = new ServiceCollection();
        services.AddSingleton(configuration);
        services.AddSingleton(environment);
        services.AddLogging(logging => logging.AddSerilog(logger, dispose: false));
        services.AddSingleton(logger);

        services.AddInfrastructureShared(migrationsConnectionString);
        services.AddInvoicingModule(configuration);
        services.AddTaxationModule(configuration);
        services.AddComplianceTeifModule(configuration, environment);
        services.AddSubmissionModule(configuration);
        services.AddAuditModule(configuration);
        services.AddIdentityModule(configuration);

        await using var serviceProvider = services.BuildServiceProvider();
        await using var scope = serviceProvider.CreateAsyncScope();

        var migrationRunners = scope.ServiceProvider.GetServices<IDbMigrationRunner>();
        foreach (var runner in migrationRunners)
        {
            await runner.MigrateAsync(cancellationToken);
        }

        await DatabaseRuntimeRoleProvisioner.ApplyAsync(
            migrationsConnectionString,
            runtimeRoleName,
            runtimePassword,
            requireAllModuleSchemas: true,
            cancellationToken: cancellationToken);

        logger.Information(
            "Applied EF Core migrations and reconciled least-privilege database grants for runtime role {RuntimeRole}.",
            runtimeRoleName);

        if (string.Equals(configuration["SEED_DEV_USERS"], "true", StringComparison.OrdinalIgnoreCase))
        {
            if (environment.IsDevelopment())
            {
                var seeders = scope.ServiceProvider.GetServices<IDevDataSeeder>();
                foreach (var seeder in seeders)
                {
                    await seeder.SeedAsync(cancellationToken);
                }

                logger.Information("Completed Development database seeding via owner role.");
            }
            else
            {
                logger.Warning(
                    "SEED_DEV_USERS=true ignored: environment is {Env}, dev seeding only runs in Development",
                    environment.EnvironmentName);
            }
        }

        return 0;
    }
}
