namespace TunisiaEInvoicing.Api.Observability;

using System;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using TunisiaEInvoicing.Infrastructure.Shared;

internal static class ObservabilityServiceCollectionExtensions
{
    public const string ServiceName = "tunisia-einvoicing-api";

    public static IServiceCollection AddApiObservability(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);

        services.AddOptions<ObservabilityOptions>()
            .Bind(configuration.GetSection(ObservabilityOptions.SectionName));

        var otlpEndpoint = ObservabilityOptions.ResolveOtlpEndpoint(configuration);
        var consoleEnabled = environment.IsDevelopment() &&
            configuration.GetValue<bool>($"{ObservabilityOptions.SectionName}:ConsoleExporter:Enabled");

        services.AddSingleton<RedactingActivityProcessor>();

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                serviceName: ServiceName,
                serviceVersion: TunisiaEInvoicingTelemetry.ServiceVersion))
            .WithTracing(tracing =>
            {
                tracing
                    .AddSource(TunisiaEInvoicingTelemetry.ActivitySourceName)
                    .AddAspNetCoreInstrumentation(options =>
                    {
                        options.RecordException = false;
                    })
                    .AddHttpClientInstrumentation(options =>
                    {
                        options.RecordException = false;
                    })
                    .AddNpgsql()
                    // Must stay registered before exporters so tag scrubbing and Recorded=false event suppression apply first.
                    .AddProcessor<RedactingActivityProcessor>();

                if (otlpEndpoint is not null)
                {
                    tracing.AddOtlpExporter(options => options.Endpoint = otlpEndpoint);
                }

                if (consoleEnabled)
                {
                    tracing.AddConsoleExporter();
                }
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddMeter(TunisiaEInvoicingTelemetry.MeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation()
                    .AddNpgsqlInstrumentation();

                if (otlpEndpoint is not null)
                {
                    metrics.AddOtlpExporter(options => options.Endpoint = otlpEndpoint);
                }

                if (consoleEnabled)
                {
                    metrics.AddConsoleExporter();
                }
            });

        return services;
    }
}
