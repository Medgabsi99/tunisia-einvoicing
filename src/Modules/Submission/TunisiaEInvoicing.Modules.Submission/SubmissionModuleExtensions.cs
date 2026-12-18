namespace TunisiaEInvoicing.Modules.Submission;

using System;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Submission.Persistence;

public static class SubmissionModuleExtensions
{
    public static IServiceCollection AddSubmissionModule(
        this IServiceCollection services,
        IConfiguration? configuration = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        var workerOptionsBuilder = services.AddOptions<SubmissionWorkerOptions>();
        if (configuration is not null)
        {
            workerOptionsBuilder.Bind(configuration.GetSection(SubmissionWorkerOptions.SectionName));
        }

        workerOptionsBuilder.ValidateOnStart();
        services.AddSingleton<IValidateOptions<SubmissionWorkerOptions>, SubmissionWorkerOptionsValidator>();

        var gatewayOptionsBuilder = services.AddOptions<SubmissionGatewayOptions>();
        if (configuration is not null)
        {
            gatewayOptionsBuilder.Bind(configuration.GetSection(SubmissionGatewayOptions.SectionName));
        }

        gatewayOptionsBuilder.ValidateOnStart();
        services.AddSingleton<IValidateOptions<SubmissionGatewayOptions>, SubmissionGatewayOptionsValidator>();

        var resubmitOptionsBuilder = services.AddOptions<SubmissionResubmitOptions>();
        if (configuration is not null)
        {
            resubmitOptionsBuilder.Bind(configuration.GetSection(SubmissionResubmitOptions.SectionName));
        }

        resubmitOptionsBuilder.ValidateOnStart();
        services.AddSingleton<IValidateOptions<SubmissionResubmitOptions>, SubmissionResubmitOptionsValidator>();

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISubmissionRandom, SystemSubmissionRandom>();
        services.TryAddSingleton<ISubmissionWorkerHooks, NoOpSubmissionWorkerHooks>();

        services.AddScoped<ISubmissionModule, SubmissionModule>();

        services.AddDbContext<SubmissionDbContext>((sp, options) =>
        {
            var uow = sp.GetRequiredService<IUnitOfWork>();
            options.UseNpgsql(uow.Connection, npgsqlOptions =>
            {
                npgsqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "submission");
            });
        });

        services.AddScoped<IDbMigrationRunner, SubmissionMigrationRunner>();
        services.AddScoped<ISubmissionService, SubmissionService>();
        services.AddSingleton<IMockTtnReceiptVerifier, MockTtnReceiptVerifier>();

        services.AddHttpClient<IMockTtnGatewayClient, MockTtnGatewayClient>((sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<SubmissionGatewayOptions>>().Value;
            client.Timeout = opts.AttemptTimeout;
            if (!string.IsNullOrWhiteSpace(opts.BaseUrl) &&
                Uri.TryCreate(opts.BaseUrl, UriKind.Absolute, out var baseUri))
            {
                client.BaseAddress = baseUri;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        });

        services.AddHttpClient(MockTtnReceiptVerifier.GatewayHttpClientName, (sp, client) =>
        {
            var opts = sp.GetRequiredService<IOptions<SubmissionGatewayOptions>>().Value;
            client.Timeout = opts.AttemptTimeout;
            if (!string.IsNullOrWhiteSpace(opts.BaseUrl) &&
                Uri.TryCreate(opts.BaseUrl, UriKind.Absolute, out var baseUri))
            {
                client.BaseAddress = baseUri;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false
        });

        services.AddSingleton<SubmissionWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<SubmissionWorker>());

        return services;
    }
}

internal sealed class SubmissionModule : ISubmissionModule
{
}
