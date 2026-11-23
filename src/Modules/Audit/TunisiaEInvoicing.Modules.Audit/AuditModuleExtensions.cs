namespace TunisiaEInvoicing.Modules.Audit;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Audit.Contracts;

public static class AuditModuleExtensions
{
    public static IServiceCollection AddAuditModule(this IServiceCollection services)
    {
        services.AddScoped<IAuditModule, AuditModule>();
        return services;
    }
}

internal sealed class AuditModule : IAuditModule
{
}
