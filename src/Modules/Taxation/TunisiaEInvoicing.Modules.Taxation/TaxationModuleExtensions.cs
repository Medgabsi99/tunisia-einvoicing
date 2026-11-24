namespace TunisiaEInvoicing.Modules.Taxation;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Persistence;

public static class TaxationModuleExtensions
{
    public static IServiceCollection AddTaxationModule(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddSingleton<IRoundingPolicy, HalfUpRoundingPolicy>();
        services.AddSingleton<IMatriculeFiscalCheckStrategy, DefaultMatriculeFiscalCheckStrategy>();
        services.AddSingleton<IMatriculeFiscalValidator, MatriculeFiscalValidator>();

        // SampleTaxConfigurationProvider kept available for unit tests
        services.AddSingleton<SampleTaxConfigurationProvider>();

        // Production persistence-backed provider reading effective-dated records from DB
        services.AddScoped<DbTaxConfigurationProvider>();
        services.AddScoped<IVatRateProvider>(sp => sp.GetRequiredService<DbTaxConfigurationProvider>());
        services.AddScoped<IFiscalStampProvider>(sp => sp.GetRequiredService<DbTaxConfigurationProvider>());

        services.AddScoped<ITaxCalculator, TaxCalculator>();
        services.AddScoped<ITaxationModule, TaxationModule>();

        services.AddDbContext<TaxationDbContext>((sp, options) =>
        {
            var uow = sp.GetService<IUnitOfWork>();
            if (uow is not null)
            {
                options.UseNpgsql(uow.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"));
                return;
            }

            var config = sp.GetService<IConfiguration>() ?? configuration;
            var connectionString = config?.GetConnectionString("DefaultConnection")
                ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                ?? Environment.GetEnvironmentVariable("DATABASE_URL");

            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                options.UseNpgsql(connectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "taxation"));
            }
        });

        services.AddScoped<IDbMigrationRunner, TaxationMigrationRunner>();

        return services;
    }
}

internal sealed class TaxationModule : ITaxationModule
{
}
