namespace TunisiaEInvoicing.Modules.Invoicing;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;

public static class InvoicingModuleExtensions
{
    public static IServiceCollection AddInvoicingModule(this IServiceCollection services)
    {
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
        services.AddScoped<AdministrativeInvoiceQueryHandler>();
        services.AddScoped<INumberSequenceAllocator, PostgresNumberSequenceAllocator>();
        services.AddScoped<IIssueInvoiceService, IssueInvoiceService>();
        services.AddScoped<IInvoiceApplicationService, InvoiceApplicationService>();

        return services;
    }
}

internal sealed class InvoicingModule : IInvoicingModule
{
}
