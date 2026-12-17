namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry;
using OpenTelemetry.Trace;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class ObservabilityAndRateLimitIntegrationTests(ApiPostgresFixture fixture)
{
    [Fact]
    public async Task EndToEndLifecycle_EmitsDomainAndNpgsqlSpans_WithoutLeakingFiscalPii_AndEnforcesExpensiveRateLimitPerUser()
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "ObsIntP@ss#2026!";
        var adminEmail = $"obs-adm-{Guid.NewGuid():N}@tenant.tn";
        var auditorEmail = $"obs-aud-{Guid.NewGuid():N}@tenant.tn";
        const string sensitiveCustomerName = "OBS-CONFIDENTIAL-CLIENT-SARL";
        const string sensitiveCustomerMf = "8887776/A/A/M/000";

        await using (var db = fixture.CreateIdentityContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.Users.AddRange(
                new User(Guid.NewGuid(), tenantId, adminEmail, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
                new User(Guid.NewGuid(), tenantId, auditorEmail, hasher.HashPassword(null!, password), UserRole.Auditor, now, true));
            await db.SaveChangesAsync();
        }

        var exportedActivities = new ConcurrentQueue<Activity>();

        using var factory = fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RateLimiting:Global:PermitLimit", "100");
            builder.UseSetting("RateLimiting:Expensive:PermitLimit", "2");
            builder.UseSetting("RateLimiting:Expensive:WindowSeconds", "60");
            builder.ConfigureServices(services =>
            {
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
            });
        });

        var adminClient = factory.CreateClient();
        var auditorClient = factory.CreateClient();

        // Trace login + profile + draft + issue + sign + audit/verify under a unique W3C traceparent
        var traceId = ActivityTraceId.CreateRandom().ToString();
        static void AttachTraceparent(HttpRequestMessage req, string tId)
            => req.Headers.TryAddWithoutValidation("traceparent", $"00-{tId}-{ActivitySpanId.CreateRandom()}-01");

        var adminLogin = await (await adminClient.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(adminEmail, password)))
            .Content.ReadFromJsonAsync<LoginResponse>();
        var auditorLogin = await (await auditorClient.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(auditorEmail, password)))
            .Content.ReadFromJsonAsync<LoginResponse>();

        Assert.NotNull(adminLogin);
        Assert.NotNull(auditorLogin);

        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminLogin!.AccessToken);
        auditorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorLogin!.AccessToken);

        Assert.Equal(HttpStatusCode.Created, (await adminClient.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Observability Supplier SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "10 Rue Tel, Tunis"
        })).StatusCode);

        using var draftReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(new
            {
                issueDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                customer = new
                {
                    name = sensitiveCustomerName,
                    address = "22 Rue Client, Tunis",
                    matriculeFiscal = sensitiveCustomerMf
                },
                lines = new[]
                {
                    new
                    {
                        description = "Prestation confidentielle",
                        quantity = 1m,
                        unitPriceExclTax = 100.000m,
                        vatRate = 0.19m
                    }
                }
            })
        };
        draftReq.Headers.TryAddWithoutValidation("Idempotency-Key", $"obs-int-{Guid.NewGuid():N}");
        AttachTraceparent(draftReq, traceId);

        var draftResp = await adminClient.SendAsync(draftReq);
        Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
        using var draftDoc = JsonDocument.Parse(await draftResp.Content.ReadAsStringAsync());
        var invoiceId = draftDoc.RootElement.GetProperty("id").GetGuid();

        using (var issueReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{invoiceId}/issue"))
        {
            AttachTraceparent(issueReq, traceId);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(issueReq)).StatusCode);
        }

        using (var signReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{invoiceId}/sign"))
        {
            AttachTraceparent(signReq, traceId);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(signReq)).StatusCode);
        }

        // Verify ExpensiveEndpointPolicy limit = 2 per user on /api/v1/audit/verify
        using (var verifyReq1 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/audit/verify"))
        {
            AttachTraceparent(verifyReq1, traceId);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(verifyReq1)).StatusCode);
        }

        using (var verifyReq2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/audit/verify"))
        {
            AttachTraceparent(verifyReq2, traceId);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.SendAsync(verifyReq2)).StatusCode);
        }

        var adminBlocked = await adminClient.GetAsync("/api/v1/audit/verify");
        Assert.Equal(HttpStatusCode.TooManyRequests, adminBlocked.StatusCode);
        Assert.True(adminBlocked.Headers.Contains("Retry-After"));
        using (var blockedDoc = JsonDocument.Parse(await adminBlocked.Content.ReadAsStringAsync()))
        {
            Assert.Equal("rate_limit.exceeded", blockedDoc.RootElement.GetProperty("code").GetString());
            Assert.False(string.IsNullOrWhiteSpace(blockedDoc.RootElement.GetProperty("traceId").GetString()));
        }

        // Auditor has an independent user bucket even over the same TestServer host
        Assert.Equal(HttpStatusCode.OK, (await auditorClient.GetAsync("/api/v1/audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await auditorClient.GetAsync("/api/v1/audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await auditorClient.GetAsync("/api/v1/audit/verify")).StatusCode);

        // Wait briefly for ASP.NET Core / Npgsql spans matching our unique W3C traceId
        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline &&
               !exportedActivities.Any(a => string.Equals(a.TraceId.ToString(), traceId, StringComparison.Ordinal) &&
                                            a.OperationName == "Audit.Chain.Verify"))
        {
            await Task.Delay(20);
        }

        var traceSpans = exportedActivities
            .Where(a => string.Equals(a.TraceId.ToString(), traceId, StringComparison.Ordinal))
            .ToArray();

        Assert.Contains(traceSpans, a => a.OperationName == "Invoice.Issue");
        Assert.Contains(traceSpans, a => a.OperationName == "Invoice.Sign");
        Assert.Contains(traceSpans, a => a.OperationName == "Audit.Chain.Verify");
        var npgsqlSpans = traceSpans
            .Where(a => string.Equals(a.Source.Name, "Npgsql", StringComparison.Ordinal))
            .ToArray();
        Assert.NotEmpty(npgsqlSpans);
        Assert.Contains(npgsqlSpans, s => s.TagObjects.Any(t =>
            string.Equals(t.Key, "db.query.text", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(t.Key, "db.statement", StringComparison.OrdinalIgnoreCase)));

        foreach (var dbSpan in npgsqlSpans)
        {
            var dbQueryTags = dbSpan.TagObjects
                .Where(t => string.Equals(t.Key, "db.query.text", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(t.Key, "db.statement", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            foreach (var qTag in dbQueryTags)
            {
                var sql = qTag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain(sensitiveCustomerName, sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(sensitiveCustomerMf, sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Prestation confidentielle", sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("1234567/A/A/M/000", sql, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Observability Supplier SARL", sql, StringComparison.Ordinal);
                Assert.DoesNotContain(password, sql, StringComparison.Ordinal);
            }
        }

        foreach (var span in traceSpans)
        {
            Assert.DoesNotContain(sensitiveCustomerName, span.DisplayName, StringComparison.OrdinalIgnoreCase);
            foreach (var tag in span.TagObjects)
            {
                var value = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain(password, value, StringComparison.Ordinal);
                Assert.DoesNotContain(adminLogin.AccessToken, value, StringComparison.Ordinal);
                Assert.DoesNotContain(sensitiveCustomerName, value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(sensitiveCustomerMf, value, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var evt in span.Events)
            {
                Assert.DoesNotContain(sensitiveCustomerName, evt.Name, StringComparison.OrdinalIgnoreCase);
                foreach (var evtTag in evt.Tags)
                {
                    var val = evtTag.Value?.ToString() ?? string.Empty;
                    Assert.DoesNotContain(password, val, StringComparison.Ordinal);
                    Assert.DoesNotContain(adminLogin.AccessToken, val, StringComparison.Ordinal);
                    Assert.DoesNotContain(sensitiveCustomerName, val, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(sensitiveCustomerMf, val, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public async Task UniqueConstraintViolation_ThroughRealApi_DoesNotLeakSentinelInSpanTagsEventsStatusOrDisplayName()
    {
        // Fixed unique sentinel GUID so concurrent PUT /api/v1/tenant/profile produces a real 23505
        // unique-constraint violation carrying DETAIL: Key (tenant_id)=(deadbeef-...) already exists.
        var sentinelGuid = new Guid("deadbeef-1111-4222-8333-444455556666");
        var sentinelTenantId = new TenantId(sentinelGuid);
        var sentinelText = sentinelGuid.ToString();
        var hasher = new PasswordHasher<User>();
        const string password = "UniqueErrP@ss#2026!";
        var adminEmail = $"uniq-adm-{sentinelGuid:N}@tenant.tn";

        await using (var db = fixture.CreateIdentityContext())
        {
            db.Users.Add(new User(
                Guid.NewGuid(),
                sentinelTenantId,
                adminEmail,
                hasher.HashPassword(null!, password),
                UserRole.Admin,
                DateTimeOffset.UtcNow,
                true));
            await db.SaveChangesAsync();
        }

        var exportedActivities = new ConcurrentQueue<Activity>();
        var enteredFirstWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var factory = fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
            // Simulate a connection string configured with Include Error Detail=true so PostgreSQL includes
            // row key values inside PostgresException.Message ("DETAIL: Key (tenant_id)=(deadbeef-...) already exists.").
            builder.UseSetting("ConnectionStrings:DefaultConnection", $"{fixture.ConnectionString};Include Error Detail=true");
            builder.UseSetting("RateLimiting:Global:PermitLimit", "100");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IAuditLogWriter>();
                services.AddScoped<IAuditLogWriter>(_ => new HoldFirstProfileAuditWriter(enteredFirstWrite));
                services.ConfigureOpenTelemetryTracerProvider(tracer =>
                    tracer.AddProcessor(new SimpleActivityExportProcessor(new InMemoryActivityExporter(exportedActivities))));
            });
        });

        var c1 = factory.CreateClient();
        var login = await (await c1.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(adminEmail, password)))
            .Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);

        c1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login!.AccessToken);
        var c2 = factory.CreateClient();
        c2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.AccessToken);

        var conflictTraceId = ActivityTraceId.CreateRandom().ToString();
        var payload = new
        {
            legalName = "Sentinel Race Supplier SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "10 Rue Sentinel, Tunis"
        };

        var req1 = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(payload)
        };
        var t1 = c1.SendAsync(req1);

        var ready = await Task.WhenAny(enteredFirstWrite.Task, t1, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(enteredFirstWrite.Task, ready);

        var req2 = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(payload)
        };
        req2.Headers.TryAddWithoutValidation("traceparent", $"00-{conflictTraceId}-{ActivitySpanId.CreateRandom()}-01");
        var t2 = c2.SendAsync(req2);

        var responses = await Task.WhenAll(t1, t2);
        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => s).ToArray();
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], statuses);

        using (var conflictDoc = JsonDocument.Parse(await responses.Single(r => r.StatusCode == HttpStatusCode.Conflict).Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.profile_conflict", conflictDoc.RootElement.GetProperty("code").GetString());
        }

        // Wait until all spans for conflictTraceId (including the HTTP PUT server span) are exported.
        var deadline = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < deadline &&
               !exportedActivities.Any(a => string.Equals(a.TraceId.ToString(), conflictTraceId, StringComparison.Ordinal) &&
                                            a.Kind == ActivityKind.Server))
        {
            await Task.Delay(20);
        }

        var conflictSpans = exportedActivities
            .Where(a => string.Equals(a.TraceId.ToString(), conflictTraceId, StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(conflictSpans);
        Assert.Contains(conflictSpans, s => s.Kind == ActivityKind.Server);

        foreach (var span in conflictSpans)
        {
            Assert.DoesNotContain(sentinelText, span.DisplayName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sentinelText, span.StatusDescription ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            foreach (var tag in span.TagObjects)
            {
                var value = tag.Value?.ToString() ?? string.Empty;
                Assert.DoesNotContain(sentinelText, tag.Key, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(sentinelText, value, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Key (tenant_id)=", value, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var evt in span.Events)
            {
                Assert.DoesNotContain(sentinelText, evt.Name, StringComparison.OrdinalIgnoreCase);
                foreach (var evtTag in evt.Tags)
                {
                    var evtVal = evtTag.Value?.ToString() ?? string.Empty;
                    Assert.DoesNotContain(sentinelText, evtTag.Key, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(sentinelText, evtVal, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Key (tenant_id)=", evtVal, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    private sealed class HoldFirstProfileAuditWriter(TaskCompletionSource<bool> enteredWrite) : IAuditLogWriter
    {
        private int _heldOnce;

        public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, "TenantProfileCreated", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _heldOnce, 1) == 0)
            {
                enteredWrite.TrySetResult(true);
                await Task.Delay(250, cancellationToken);
            }
        }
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
}
