namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

public static class ComplianceTeifModuleExtensions
{
    public static IServiceCollection AddComplianceTeifModule(this IServiceCollection services)
    {
        services.AddScoped<IComplianceTeifModule, ComplianceTeifModule>();
        return services;
    }
}

internal sealed class ComplianceTeifModule : IComplianceTeifModule
{
}
