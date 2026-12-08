namespace TunisiaEInvoicing.Modules.Invoicing;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;

public static class InvoicingModuleExtensions
{
    public static IServiceCollection AddInvoicingModule(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        services.AddOptions<IdempotencyOptions>();

        var cleanupOptionsBuilder = services.AddOptions<IdempotencyCleanupOptions>();
        if (configuration is not null)
        {
            cleanupOptionsBuilder.Bind(configuration.GetSection(IdempotencyCleanupOptions.SectionName));
        }

        cleanupOptionsBuilder.ValidateOnStart();
        services.AddSingleton<IValidateOptions<IdempotencyCleanupOptions>, IdempotencyCleanupOptionsValidator>();

        services.AddScoped<IInvoicingModule, InvoicingModule>();

        services.AddDbContext<InvoicingDbContext>((sp, options) =>
        {
            var uow = sp.GetRequiredService<IUnitOfWork>();
            options.UseNpgsql(uow.Connection, npgsqlOptions =>
            {
                npgsqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing");
            });
        });

        services.AddScoped<IDbMigrationRunner, InvoicingMigrationRunner>();
        services.AddScoped<IDevDataSeeder, InvoicingSeedService>();
        services.AddScoped<AdministrativeInvoiceQueryHandler>();
        services.AddScoped<INumberSequenceAllocator, PostgresNumberSequenceAllocator>();
        services.AddScoped<IIssueInvoiceService, IssueInvoiceService>();
        services.AddScoped<ISignInvoiceService, SignInvoiceService>();
        services.AddScoped<IInvoiceSubmissionStateService, InvoiceSubmissionStateService>();
        services.AddScoped<IInvoicePdfReadService, InvoicePdfReadService>();
        services.AddScoped<IInvoiceApplicationService, InvoiceApplicationService>();
        services.AddScoped<ITenantProfileService, TenantProfileService>();
        services.AddHostedService<IdempotencyKeyCleanupWorker>();

        return services;
    }
}

internal sealed class InvoicingModule : IInvoicingModule
{
}
