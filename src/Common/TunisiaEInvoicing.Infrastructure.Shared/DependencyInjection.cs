namespace TunisiaEInvoicing.Infrastructure.Shared;

using Microsoft.Extensions.DependencyInjection;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructureShared(this IServiceCollection services, string? connectionString = null)
    {
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddHttpContextAccessor();
        services.AddScoped<ITenantContext, ClaimsTenantContext>();

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(connectionString));
        }

        return services;
    }
}
