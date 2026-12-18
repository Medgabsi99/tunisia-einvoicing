namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using Xunit;

public sealed class ObservabilityAndCorrelationTests
{
    [Fact]
    public async Task LoginAndQueryStringRequest_RedactsPasswordTokenQueryStringAndHeadersFromSpans_WhileCorrelatingLogsAndProblemDetailsTraceId()
    {
        const string secretPassword = "ObsSecretPassword#2026!";
        const string querySecret = "QUERY-SECRET-LEAK-9988";
        var exportedActivities = new ConcurrentQueue<Activity>();
        var logSink = new CapturingLogSink();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(logSink);
                services.AddScoped<IAuthenticationService>(sp =>
                    new StubSuccessAuthService(sp.GetRequiredService<ITokenService>(), userId, tenantId));
                services.AddScoped<IInvoiceApplicationService, StubNotFoundInvoiceService>();
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
            });
        });

        using var client = factory.CreateClient();

        // 1. Login request carrying a raw secret password in the body (with explicit W3C traceparent for deterministic lookup)
        var loginTraceId = ActivityTraceId.CreateRandom().ToString();
        var loginParentSpanId = ActivitySpanId.CreateRandom().ToString();
        using var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest("obs-user@tenant.tn", secretPassword))
        };
        loginReq.Headers.TryAddWithoutValidation("traceparent", $"00-{loginTraceId}-{loginParentSpanId}-01");

        var loginResp = await client.SendAsync(loginReq);
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);
        var loginDto = await loginResp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(loginDto);
        var rawToken = loginDto!.AccessToken;

        // 2. Authenticated GET carrying sensitive query params + Bearer token without traceparent (API starts native W3C TraceId)
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawToken);
        var notFoundResp = await client.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}?apiKey={querySecret}&token={querySecret}");
        Assert.Equal(HttpStatusCode.NotFound, notFoundResp.StatusCode);

        var problemJson = await notFoundResp.Content.ReadAsStringAsync();
        using var problemDoc = JsonDocument.Parse(problemJson);
        Assert.Equal("invoice.not_found", problemDoc.RootElement.GetProperty("code").GetString());
        var problemTraceId = problemDoc.RootElement.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(problemTraceId));
        Assert.Equal(32, problemTraceId!.Length);

        var loginSpan = await WaitForServerSpanAsync(exportedActivities, loginTraceId);
        var notFoundSpan = await WaitForServerSpanAsync(exportedActivities, problemTraceId);

        Assert.All(new[] { loginSpan, notFoundSpan }, activity =>
        {
            Assert.DoesNotContain(secretPassword, activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawToken, activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(querySecret, activity.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(activity.Events);

            foreach (var tag in activity.TagObjects)
            {
                Assert.False(string.Equals(tag.Key, "url.query", StringComparison.OrdinalIgnoreCase), "url.query tag must be scrubbed.");
                Assert.False(tag.Key.StartsWith("http.request.header.", StringComparison.OrdinalIgnoreCase));
                Assert.False(tag.Key.StartsWith("http.request.body", StringComparison.OrdinalIgnoreCase));
                Assert.False(tag.Key.StartsWith("http.response.body", StringComparison.OrdinalIgnoreCase));

                var val = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain(secretPassword, val, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(rawToken, val, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain($"Bearer {rawToken}", val, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(querySecret, val, StringComparison.OrdinalIgnoreCase);

                if (tag.Key is "url.full" or "http.url" or "http.target")
                {
                    Assert.DoesNotContain("?", val, StringComparison.Ordinal);
                }
            }
        });

        // Verify Serilog logs include the exact matching TraceId without leaking password/token
        var correlatedLogFound = await WaitUntilAsync(() =>
            logSink.Events.Any(e =>
                e.Properties.TryGetValue("TraceId", out var prop) &&
                string.Equals(prop.ToString().Trim('"'), problemTraceId, StringComparison.Ordinal)));
        Assert.True(correlatedLogFound, $"Expected a Serilog event carrying TraceId '{problemTraceId}'.");

        foreach (var evt in logSink.Events)
        {
            var rendered = evt.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(secretPassword, rendered, StringComparison.Ordinal);
            Assert.DoesNotContain(rawToken, rendered, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task UnhandledException_DoesNotLeakExceptionMessageIntoSpans_AndMatchesProblemDetailsTraceId()
    {
        const string sensitiveExMessage = "SENSITIVE-CONNECTION-SECRET-LEAK-777";
        var exportedActivities = new ConcurrentQueue<Activity>();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IInvoicePdfService>(_ => new ThrowingPdfService(sensitiveExMessage));
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
            });
        });

        using var scope = factory.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "ex-test@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
        var token = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var resp = await client.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf");
        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);

        var json = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("server.internal_error", doc.RootElement.GetProperty("code").GetString());
        var traceId = doc.RootElement.GetProperty("traceId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(traceId));

        var matchingSpan = await WaitForServerSpanAsync(exportedActivities, traceId!);

        Assert.Empty(matchingSpan.Events);
        Assert.DoesNotContain(sensitiveExMessage, matchingSpan.StatusDescription ?? string.Empty, StringComparison.Ordinal);
        foreach (var tag in matchingSpan.TagObjects)
        {
            Assert.False(tag.Key.StartsWith("exception.", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sensitiveExMessage, tag.Value?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DomainTelemetry_EmitsExpectedSpansAndCounters_WithLowCardinalityTagsOnly()
    {
        var exportedActivities = new ConcurrentQueue<Activity>();
        var exportedMetrics = new ConcurrentQueue<MetricSnapshot>();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
                services.ConfigureOpenTelemetryMeterProvider(meter =>
                    meter.AddReader(new PeriodicExportingMetricReader(new InMemoryMetricExporter(exportedMetrics), exportIntervalMilliseconds: 60_000)));
            });
        });

        using var _client = factory.CreateClient();
        _ = factory.Services.GetRequiredService<TracerProvider>();
        var meterProvider = factory.Services.GetRequiredService<MeterProvider>();

        var priorActivity = Activity.Current;
        Activity.Current = null;
        try
        {
            using (var issueAct = TunisiaEInvoicingTelemetry.StartInvoiceIssue())
            {
                TunisiaEInvoicingTelemetry.RecordInvoiceIssued(issueAct, "Invoice");
            }

            using (var signAct = TunisiaEInvoicingTelemetry.StartInvoiceSign())
            {
                TunisiaEInvoicingTelemetry.RecordInvoiceSigned(signAct, "DevMock");
            }

            using (var submitAct = TunisiaEInvoicingTelemetry.StartInvoiceSubmit())
            {
                TunisiaEInvoicingTelemetry.RecordInvoiceSubmitted(submitAct);
            }

            using (var resubmitAct = TunisiaEInvoicingTelemetry.StartSubmissionResubmit())
            {
                TunisiaEInvoicingTelemetry.RecordSubmissionResubmitted(resubmitAct, resubmitCount: 1);
            }

            using (var claimAct = TunisiaEInvoicingTelemetry.StartSubmissionWorkerClaim())
            {
                TunisiaEInvoicingTelemetry.RecordSubmissionWorkerBatch(claimAct, claimedCount: 2, reapedCount: 0);
            }

            using (var attemptAct = TunisiaEInvoicingTelemetry.StartSubmissionWorkerAttempt(1))
            {
                TunisiaEInvoicingTelemetry.RecordSubmissionAttemptOutcome(attemptAct, "Succeeded");
            }

            using (var auditAct = TunisiaEInvoicingTelemetry.StartAuditChainVerify())
            {
                TunisiaEInvoicingTelemetry.RecordAuditChainVerified(auditAct, isValid: true, failureReason: null);
            }
        }
        finally
        {
            Activity.Current = priorActivity;
        }

        Assert.True(meterProvider.ForceFlush(5000));

        var domainSpans = exportedActivities
            .Where(a => string.Equals(a.Source.Name, TunisiaEInvoicingTelemetry.ActivitySourceName, StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(domainSpans, s => s.OperationName == "Invoice.Issue");
        Assert.Contains(domainSpans, s => s.OperationName == "Invoice.Sign");
        Assert.Contains(domainSpans, s => s.OperationName == "Invoice.Submit");
        Assert.Contains(domainSpans, s => s.OperationName == "Submission.Resubmit");
        Assert.Contains(domainSpans, s => s.OperationName == "Submission.Worker.Claim");
        Assert.Contains(domainSpans, s => s.OperationName == "Submission.Worker.Attempt");
        Assert.Contains(domainSpans, s => s.OperationName == "Audit.Chain.Verify");

        foreach (var span in domainSpans)
        {
            foreach (var tag in span.TagObjects)
            {
                Assert.DoesNotContain("tenant", tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("invoice_id", tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("customer", tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("matricule", tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("email", tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("ip", tag.Key, StringComparison.OrdinalIgnoreCase);
            }
        }

        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.invoices.issued");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.invoices.signed");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.invoices.submitted");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.submission.resubmitted");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.submission.worker.claims");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.submission.attempts");
        Assert.Contains(exportedMetrics, m => m.Name == "einvoicing.audit.verifications");
    }

    [Fact]
    public async Task CollectorAbsent_WithOtlpEndpointConfigured_DoesNotBreakStartupOrHealth()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4399");
        });

        using var client = factory.CreateClient();
        var resp = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
    }

    [Fact]
    public async Task PublicMetricsEndpoint_IsNotMapped_AndNeverPubliclyExposed()
    {
        using var factory = ApiUnitTestFactory.Create();
        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        Assert.DoesNotContain(
            endpointDataSource.Endpoints.OfType<RouteEndpoint>(),
            e => (e.RoutePattern.RawText ?? string.Empty).Contains("metrics", StringComparison.OrdinalIgnoreCase));

        using var client = factory.CreateClient();

        // FallbackPolicy blocks anonymous requests (401), and no /metrics route exists (404 when authenticated).
        var anonResp = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);

        using var scope = factory.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "metrics-check@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Bearer",
            tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow));

        var authResp = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.NotFound, authResp.StatusCode);
    }

    [Fact]
    public async Task OutboundHttpClient_RedactsGatewayApiKeyAuthorizationHeaderAndQueryStringFromClientSpans()
    {
        const string gatewaySecret = "MOCK-TTN-SECRET-KEY-4455";
        const string bearerSecret = "eyJhbGciOiJSUzI1NiJ9.FAKECLIENTTOKEN";
        const string querySecret = "OUTBOUND-QUERY-SECRET-3322";
        var exportedActivities = new ConcurrentQueue<Activity>();

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            await using var stream = socket.GetStream();
            var buf = new byte[1024];
            _ = await stream.ReadAsync(buf);
            var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{}");
            await stream.WriteAsync(reply);
        });

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient("RedactionProbe");
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
            });
        });

        _ = factory.CreateClient();
        _ = factory.Services.GetRequiredService<TracerProvider>();
        var httpClientFactory = factory.Services.GetRequiredService<IHttpClientFactory>();
        var outboundClient = httpClientFactory.CreateClient("RedactionProbe");

        var priorActivity = Activity.Current;
        Activity.Current = null;
        try
        {
            using var outboundReq = new HttpRequestMessage(
                HttpMethod.Post,
                $"http://127.0.0.1:{port}/mock-ttn/v0/invoices?apiKey={querySecret}")
            {
                Content = new StringContent("<PlaceholderTeifInvoice/>")
            };
            outboundReq.Headers.TryAddWithoutValidation("X-Mock-Ttn-Api-Key", gatewaySecret);
            outboundReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerSecret);

            var resp = await outboundClient.SendAsync(outboundReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            await serverTask;
        }
        finally
        {
            Activity.Current = priorActivity;
        }

        var clientSpan = await WaitForSpanAsync(
            exportedActivities,
            a => a.Kind == ActivityKind.Client &&
                 a.TagObjects.Any(t => string.Equals(t.Value?.ToString(), port.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal) ||
                                       (t.Value?.ToString()?.Contains("/mock-ttn/v0/invoices", StringComparison.Ordinal) ?? false)),
            $"Client span on port {port}");

        Assert.DoesNotContain(querySecret, clientSpan.DisplayName, StringComparison.Ordinal);
        foreach (var tag in clientSpan.TagObjects)
        {
            Assert.False(string.Equals(tag.Key, "url.query", StringComparison.OrdinalIgnoreCase));
            Assert.False(tag.Key.StartsWith("http.request.header.", StringComparison.OrdinalIgnoreCase));

            var val = tag.Value?.ToString() ?? string.Empty;
            Assert.DoesNotContain(gatewaySecret, val, StringComparison.Ordinal);
            Assert.DoesNotContain(bearerSecret, val, StringComparison.Ordinal);
            Assert.DoesNotContain(querySecret, val, StringComparison.Ordinal);
            if (tag.Key is "url.full" or "http.url" or "http.target")
            {
                Assert.DoesNotContain("?", val, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void RedactingActivityProcessor_DropsFrameworkSpansWithImmutableEventsBeforeBatchOrSimpleExport()
    {
        using var npgsqlSource = new ActivitySource("Npgsql");
        var simpleExported = new ConcurrentQueue<Activity>();
        var batchExported = new ConcurrentQueue<Activity>();
        var batchDropTestId = $"DROP-EVT-{Guid.NewGuid():N}";
        var normalSelectId = $"KEEP-SEL-{Guid.NewGuid():N}";

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.ConfigureOpenTelemetryTracerProvider(tracer => tracer
                    .AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(simpleExported)))
                    .AddProcessor(new BatchActivityExportProcessor(new InMemoryActivityExporter(batchExported))));
            });
        });

        _ = factory.CreateClient();
        var tracerProvider = factory.Services.GetRequiredService<TracerProvider>();

        var priorActivity = Activity.Current;
        Activity.Current = null;
        try
        {
            using (var clean = npgsqlSource.StartActivity("SELECT"))
            {
                clean?.SetTag("db.query.text", $"SELECT id FROM invoicing.invoices WHERE marker = @p0 /* {normalSelectId} */");
                clean?.AddEvent(new ActivityEvent("received-first-response"));
            }

            using (var leaky = npgsqlSource.StartActivity("INSERT"))
            {
                leaky?.SetTag("probe.id", batchDropTestId);
                leaky?.AddEvent(new ActivityEvent(
                    "exception",
                    tags: new ActivityTagsCollection
                    {
                        ["exception.type"] = "Npgsql.PostgresException",
                        ["exception.message"] = $"DETAIL: Key (email)=({batchDropTestId}@tenant.tn) already exists."
                    }));
            }
        }
        finally
        {
            Activity.Current = priorActivity;
        }

        Assert.True(tracerProvider.ForceFlush(5000));

        Assert.Contains(simpleExported, a => a.TagObjects.Any(t => t.Value?.ToString()?.Contains(normalSelectId, StringComparison.Ordinal) == true));
        Assert.DoesNotContain(simpleExported, a => a.Events.Any(e => !string.Equals(e.Name, "received-first-response", StringComparison.Ordinal)));
        Assert.DoesNotContain(simpleExported, a => a.TagObjects.Any(t => string.Equals(t.Value?.ToString(), batchDropTestId, StringComparison.Ordinal)));

        Assert.Contains(batchExported, a => a.TagObjects.Any(t => t.Value?.ToString()?.Contains(normalSelectId, StringComparison.Ordinal) == true));
        Assert.DoesNotContain(batchExported, a => a.Events.Any(e => !string.Equals(e.Name, "received-first-response", StringComparison.Ordinal)));
        Assert.DoesNotContain(batchExported, a => a.TagObjects.Any(t => string.Equals(t.Value?.ToString(), batchDropTestId, StringComparison.Ordinal)));
    }

    private static Task<Activity> WaitForServerSpanAsync(ConcurrentQueue<Activity> queue, string traceId) =>
        WaitForSpanAsync(queue, a => string.Equals(a.TraceId.ToString(), traceId, StringComparison.Ordinal) && a.Kind == ActivityKind.Server, traceId);

    private static async Task<Activity> WaitForSpanAsync(
        ConcurrentQueue<Activity> queue,
        Func<Activity, bool> predicate,
        string? debugLabel = null)
    {
        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline)
        {
            var found = queue.FirstOrDefault(predicate);
            if (found is not null)
            {
                return found;
            }

            await Task.Delay(15);
        }

        throw new InvalidOperationException(
            $"Timed out waiting for Activity ({debugLabel ?? "custom predicate"}). Collected TraceIds: {string.Join(", ", queue.Select(a => $"{a.DisplayName}({a.Kind}):{a.TraceId}"))}");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate)
    {
        var deadline = Environment.TickCount64 + 2000;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Delay(15);
        }

        return predicate();
    }

    private sealed class InMemoryActivityExporter(ConcurrentQueue<Activity> destination) : BaseExporter<Activity>
    {
        public override ExportResult Export(in Batch<Activity> batch)
        {
            foreach (var item in batch)
            {
                destination.Enqueue(item);
            }

            return ExportResult.Success;
        }
    }

    private sealed record MetricSnapshot(string Name);

    private sealed class InMemoryMetricExporter(ConcurrentQueue<MetricSnapshot> destination) : BaseExporter<Metric>
    {
        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                destination.Enqueue(new MetricSnapshot(metric.Name));
            }

            return ExportResult.Success;
        }
    }

    private sealed class CapturingLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class StubSuccessAuthService(ITokenService tokenService, Guid userId, Guid tenantId) : IAuthenticationService
    {
        public Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            var user = new UserDto(userId, tenantId, command.Email, UserRole.Admin, true, DateTimeOffset.UtcNow);
            var token = tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
            return Task.FromResult(new LoginResult(true, token, 900, user, null));
        }
    }

    private sealed class StubNotFoundInvoiceService : IInvoiceApplicationService
    {
        public Task<IdempotentCreateResult> CreateDraftAsync(CreateDraftInvoiceCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<InvoiceDetailContractDto?> GetByIdAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<InvoiceDetailContractDto?>(null);

        public Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
            Task.FromResult<SignedDocumentDownloadContractDto?>(null);

        public Task<InvoicePageContractDto> ListAsync(InvoiceListQuery query, CancellationToken cancellationToken = default) =>
            Task.FromResult(new InvoicePageContractDto([], query.Page, query.PageSize, 0));

        public Task<InvoiceDetailContractDto?> ReplaceDraftAsync(ReplaceDraftInvoiceCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(CreateCreditNoteDraftCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingPdfService(string secretMessage) : IInvoicePdfService
    {
        public Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(Guid invoiceId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(secretMessage);
    }
}
