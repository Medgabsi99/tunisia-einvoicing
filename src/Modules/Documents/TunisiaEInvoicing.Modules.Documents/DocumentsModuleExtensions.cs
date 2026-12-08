namespace TunisiaEInvoicing.Modules.Documents;

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Documents.Contracts;

public static class DocumentsModuleExtensions
{
    public static IServiceCollection AddDocumentsModule(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var optionsBuilder = services.AddOptions<DocumentsOptions>();
        if (configuration is not null)
        {
            optionsBuilder.Bind(configuration.GetSection(DocumentsOptions.SectionName));
        }

        services.AddScoped<IDocumentsModule, DocumentsModule>();
        services.AddScoped<IInvoicePdfService, InvoicePdfService>();

        return services;
    }
}

internal sealed class DocumentsModule : IDocumentsModule
{
}
