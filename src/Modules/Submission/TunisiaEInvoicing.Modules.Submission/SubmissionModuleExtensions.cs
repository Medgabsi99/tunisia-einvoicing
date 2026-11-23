namespace TunisiaEInvoicing.Modules.Submission;

using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Submission.Contracts;

public static class SubmissionModuleExtensions
{
    public static IServiceCollection AddSubmissionModule(this IServiceCollection services)
    {
        services.AddScoped<ISubmissionModule, SubmissionModule>();
        return services;
    }
}

internal sealed class SubmissionModule : ISubmissionModule
{
}
