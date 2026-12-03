namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

public static class ComplianceTeifModuleExtensions
{
    public static IServiceCollection AddComplianceTeifModule(
        this IServiceCollection services,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null)
    {
        _ = configuration;

        services.AddScoped<IComplianceTeifModule, ComplianceTeifModule>();
        services.AddSingleton<ITeifXmlSerializer, PlaceholderTeifXmlSerializer>();
        services.AddSingleton<ITeifSchemaValidator, PlaceholderTeifSchemaValidator>();
        services.AddSingleton<IInvoiceSignatureVerifier, InterimXmlDsigInvoiceSignatureVerifier>();
        services.AddSingleton<IInvoiceSigner, InterimXmlDsigInvoiceSigner>();

        var isDevelopmentOrTesting = environment is not null &&
            (environment.IsDevelopment() || environment.IsEnvironment("Testing"));

        if (isDevelopmentOrTesting)
        {
            services.AddSingleton<ISigningKeyProvider, DevelopmentSelfSignedKeyProvider>();
        }
        else
        {
            services.AddSingleton<ISigningKeyProvider, ConfiguredPfxKeyProvider>();
        }

        return services;
    }
}

internal sealed class ComplianceTeifModule : IComplianceTeifModule
{
}
