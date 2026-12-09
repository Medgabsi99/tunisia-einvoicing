namespace TunisiaEInvoicing.Modules.Audit;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Audit.Persistence;

public static class AuditModuleExtensions
{
    public static IServiceCollection AddAuditModule(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddScoped<IAuditModule, AuditModule>();
        services.AddScoped<IAuditLogWriter, AuditLogWriter>();
        services.AddScoped<IAuditLogQueryService, AuditLogQueryService>();
        services.AddScoped<IAuditChainVerificationService, AuditChainVerificationService>();

        services.AddDbContext<AuditDbContext>((sp, options) =>
        {
            var uow = sp.GetService<IUnitOfWork>();
            if (uow is not null)
            {
                options.UseNpgsql(uow.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"));
                return;
            }

            var config = sp.GetService<IConfiguration>() ?? configuration;
            var connectionString = config?.GetConnectionString("DefaultConnection")
                ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                ?? Environment.GetEnvironmentVariable("DATABASE_URL");

            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                options.UseNpgsql(connectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"));
            }
        });

        services.AddScoped<IDbMigrationRunner, AuditMigrationRunner>();

        return services;
    }
}

internal sealed class AuditModule : IAuditModule
{
}
