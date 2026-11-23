namespace TunisiaEInvoicing.Modules.Identity;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Identity.Contracts;

public static class IdentityModuleExtensions
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services)
    {
        services.AddScoped<IIdentityModule, IdentityModule>();
        return services;
    }
}

internal sealed class IdentityModule : IIdentityModule
{
}
