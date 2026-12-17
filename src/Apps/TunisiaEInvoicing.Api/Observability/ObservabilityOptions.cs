namespace TunisiaEInvoicing.Api.Observability;

using System;
using Microsoft.Extensions.Configuration;

internal sealed class ObservabilityOptions
{
    public const string SectionName = "Observability";

    public ConsoleExporterSettings ConsoleExporter { get; set; } = new();
    public OtlpExporterSettings Otlp { get; set; } = new();

    public static Uri? ResolveOtlpEndpoint(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var raw = configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(raw))
        {
            raw = configuration[$"{SectionName}:Otlp:Endpoint"];
        }

        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException(
                "Observability OTLP endpoint must be a valid absolute http:// or https:// URI when configured.");
        }

        return uri;
    }

    internal sealed class ConsoleExporterSettings
    {
        public bool Enabled { get; set; }
    }

    internal sealed class OtlpExporterSettings
    {
        public string? Endpoint { get; set; }
    }
}
