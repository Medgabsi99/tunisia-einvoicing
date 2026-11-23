namespace TunisiaEInvoicing.Modules.Invoicing;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

public static class InvoicingModuleExtensions
{
    public static IServiceCollection AddInvoicingModule(this IServiceCollection services)
    {
        services.AddScoped<IInvoicingModule, InvoicingModule>();
        return services;
    }
}

internal sealed class InvoicingModule : IInvoicingModule
{
}


