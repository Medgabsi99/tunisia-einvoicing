namespace TunisiaEInvoicing.Modules.Taxation;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

public static class TaxationModuleExtensions
{
    public static IServiceCollection AddTaxationModule(this IServiceCollection services)
    {
        services.AddScoped<ITaxationModule, TaxationModule>();
        return services;
    }
}

internal sealed class TaxationModule : ITaxationModule
{
}
