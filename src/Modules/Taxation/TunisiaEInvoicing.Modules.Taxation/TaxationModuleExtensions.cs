namespace TunisiaEInvoicing.Modules.Taxation;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

public static class TaxationModuleExtensions
{
    public static IServiceCollection AddTaxationModule(this IServiceCollection services)
    {
        services.AddSingleton<IRoundingPolicy, HalfUpRoundingPolicy>();
        services.AddSingleton<SampleTaxConfigurationProvider>();
        services.AddSingleton<IVatRateProvider>(sp => sp.GetRequiredService<SampleTaxConfigurationProvider>());
        services.AddSingleton<IFiscalStampProvider>(sp => sp.GetRequiredService<SampleTaxConfigurationProvider>());
        services.AddSingleton<IMatriculeFiscalCheckStrategy, DefaultMatriculeFiscalCheckStrategy>();
        services.AddSingleton<IMatriculeFiscalValidator, MatriculeFiscalValidator>();
        services.AddScoped<ITaxCalculator, TaxCalculator>();
        services.AddScoped<ITaxationModule, TaxationModule>();
        return services;
    }
}

internal sealed class TaxationModule : ITaxationModule
{
}
