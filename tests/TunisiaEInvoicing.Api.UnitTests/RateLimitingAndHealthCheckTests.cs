namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class RateLimitingAndHealthCheckTests : IClassFixture<ApiUnitTestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RateLimitingAndHealthCheckTests(ApiUnitTestWebApplicationFactory factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubAuthenticationService>();
                // TestServer leaves Connection.RemoteIpAddress as null, which ASP.NET Core's
                // ForwardedHeadersMiddleware treats as a local Unix-socket proxy under framework loopback defaults.
                // Simulate a real direct external client IP so the existing spoof test exercises direct traffic.
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.1")));
            });
        });
    }

    [Fact]
    public async Task LoginEndpoint_ExceedingSlidingWindowLimit_Returns429WithProblemDetails_IgnoresXForwardedFor_AndDoesNotRateLimitHealthOrAuthMe()
    {
        var client = _factory.CreateClient();
        var loginPayload = new LoginRequest("user@example.com", "Password#2026!");

        // Mint an access token before exhausting /api/v1/auth/login so we can verify /api/v1/auth/me afterwards
        string validToken;
        using (var scope = _factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var user = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "user@example.com", UserRole.Admin, true, DateTimeOffset.UtcNow);
            validToken = tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        // Act: send 10 requests (all allowed through, returning 401 from stub auth)
        for (var i = 0; i < 10; i++)
        {
            var allowedResponse = await client.PostAsJsonAsync("/api/v1/auth/login", loginPayload);
            Assert.Equal(HttpStatusCode.Unauthorized, allowedResponse.StatusCode);
        }

        // 11th request must be rejected by RateLimiter with 429 Too Many Requests
        var rateLimitedResponse = await client.PostAsJsonAsync("/api/v1/auth/login", loginPayload);

        // Assert 429 + ProblemDetails + Retry-After + security headers + no Server header
        Assert.Equal(HttpStatusCode.TooManyRequests, rateLimitedResponse.StatusCode);
        Assert.NotNull(rateLimitedResponse.Content.Headers.ContentType);
        Assert.Equal("application/problem+json", rateLimitedResponse.Content.Headers.ContentType.MediaType);
        Assert.True(rateLimitedResponse.Headers.Contains("Retry-After"), "Missing Retry-After header on 429 response.");
        Assert.True(rateLimitedResponse.Headers.Contains("X-Content-Type-Options"));
        Assert.False(rateLimitedResponse.Headers.Contains("Server"));

        var json = await rateLimitedResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(429, root.GetProperty("status").GetInt32());
        Assert.Equal("Too Many Requests", root.GetProperty("title").GetString());
        Assert.Contains("Rate limit exceeded", root.GetProperty("detail").GetString()!);
        Assert.DoesNotContain("Exception", json, StringComparison.OrdinalIgnoreCase);

        // Spoofing X-Forwarded-For must NOT bypass rate limiter (proxy headers are not silently trusted)
        using var spoofedRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(loginPayload)
        };
        spoofedRequest.Headers.Add("X-Forwarded-For", "203.0.113.99");
        var spoofedResponse = await client.SendAsync(spoofedRequest);
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofedResponse.StatusCode);

        // While this client IP is actively throttled (429) on /api/v1/auth/login:
        // (1) /health/* MUST NOT be rate-limited
        for (var i = 0; i < 15; i++)
        {
            var liveResponse = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);
        }

        for (var i = 0; i < 2; i++)
        {
            var readyResponse = await client.GetAsync("/health/ready");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, readyResponse.StatusCode);

            var healthResponse = await client.GetAsync("/health");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, healthResponse.StatusCode);
        }

        // (2) /api/v1/auth/me MUST NOT be rate-limited by the login limiter
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", validToken);
        for (var i = 0; i < 5; i++)
        {
            var meResponse = await client.GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.OK, meResponse.StatusCode);
        }
    }

    [Fact]
    public async Task LoginEndpoint_ParallelBurstWithinWindowLimit_Returns429FromConcurrencyLimiter()
    {
        // Deterministic proof that the 429 responses come strictly from the ConcurrencyLimiter (PermitLimit = 3)
        // and NOT from the 1-minute sliding window (PermitLimit = 10):
        // Hold 3 requests inside LoginAsync simultaneously using a synchronization barrier while dispatching 5 total requests,
        // then verify 2 are immediately rejected with 429, and after releasing the 3, a 6th request still passes (401, not 429).
        var barrier = new ConcurrencyBarrier();
        using var concurrencyFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(barrier);
                services.AddScoped<IAuthenticationService, BarrierStubAuthenticationService>();
            });
        });

        var client = concurrencyFactory.CreateClient();
        var loginPayload = new LoginRequest("concurrency@example.com", "Password#2026!");

        // Phase 1: Start 3 parallel login attempts that hold all 3 concurrency permits open
        var heldTasks = new List<Task<HttpResponseMessage>>();
        for (var i = 0; i < 3; i++)
        {
            heldTasks.Add(client.PostAsJsonAsync("/api/v1/auth/login", loginPayload));
        }

        await barrier.WaitUntilThreeEnteredAsync(TimeSpan.FromSeconds(10));

        // Phase 2: While those 3 requests are still in flight (only 5 requests total in the window < 10),
        // fire 2 more requests in parallel: both MUST be rejected immediately with 429 by ConcurrencyLimiter (QueueLimit = 0).
        var overflowTasks = new[]
        {
            client.PostAsJsonAsync("/api/v1/auth/login", loginPayload),
            client.PostAsJsonAsync("/api/v1/auth/login", loginPayload)
        };
        var overflowResponses = await Task.WhenAll(overflowTasks);

        Assert.All(overflowResponses, resp =>
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
            Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
            Assert.True(resp.Headers.Contains("Retry-After"));
        });

        // Phase 3: Release the 3 held requests and verify all 3 complete with 401
        barrier.Release();
        var heldResponses = await Task.WhenAll(heldTasks);
        Assert.All(heldResponses, resp => Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode));

        // Phase 4: Verify a 6th request succeeds cleanly with 401 (proving the 10-req/min sliding window is NOT exhausted)
        var afterReleaseResponse = await client.PostAsJsonAsync("/api/v1/auth/login", loginPayload);
        Assert.Equal(HttpStatusCode.Unauthorized, afterReleaseResponse.StatusCode);
    }

    [Fact]
    public async Task LoginEndpoint_WithConfiguredKnownNetworks_IgnoresSpoofedXForwardedForFromUntrustedRemoteIp()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("ForwardedHeaders:KnownNetworks:0", "172.16.0.0/12");
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubAuthenticationService>();
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.10")));
            });
        });

        using var client = factory.CreateClient();
        var loginPayload = new LoginRequest("user@example.com", "Password#2026!");

        for (var i = 0; i < 10; i++)
        {
            using var req = CreateLoginRequest(loginPayload, "203.0.113.50");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Untrusted proxy/client IP 198.51.100.10 must ignore spoofed X-Forwarded-For and stay in the same 198.51.100.10 bucket.
        using var spoofedReq = CreateLoginRequest(loginPayload, "203.0.113.51");
        using var spoofedResp = await client.SendAsync(spoofedReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, spoofedResp.StatusCode);
    }

    [Fact]
    public async Task LoginEndpoint_WithConfiguredKnownNetworks_UsesForwardedClientIpFromTrustedProxyForRateLimitBuckets()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("ForwardedHeaders:KnownNetworks:0", "172.16.0.0/12");
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubAuthenticationService>();
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("172.18.0.5")));
            });
        });

        using var client = factory.CreateClient();
        var loginPayload = new LoginRequest("user@example.com", "Password#2026!");

        // First forwarded client exhausts its 10-request bucket
        for (var i = 0; i < 10; i++)
        {
            using var req = CreateLoginRequest(loginPayload, "203.0.113.10");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using var clientOneBlocked = CreateLoginRequest(loginPayload, "203.0.113.10");
        using var clientOneBlockedResp = await client.SendAsync(clientOneBlocked);
        Assert.Equal(HttpStatusCode.TooManyRequests, clientOneBlockedResp.StatusCode);

        // Distinct forwarded client through the same trusted proxy receives its own full bucket
        for (var i = 0; i < 10; i++)
        {
            using var req = CreateLoginRequest(loginPayload, "203.0.113.11");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using var clientTwoBlocked = CreateLoginRequest(loginPayload, "203.0.113.11");
        using var clientTwoBlockedResp = await client.SendAsync(clientTwoBlocked);
        Assert.Equal(HttpStatusCode.TooManyRequests, clientTwoBlockedResp.StatusCode);
    }

    [Fact]
    public async Task LoginEndpoint_WithDefaultConfiguration_IgnoresXForwardedForFromNonLoopbackProxyIp()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubAuthenticationService>();
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("172.18.0.5")));
            });
        });

        using var client = factory.CreateClient();
        var loginPayload = new LoginRequest("user@example.com", "Password#2026!");

        for (var i = 0; i < 10; i++)
        {
            using var req = CreateLoginRequest(loginPayload, "203.0.113.70");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        // Without explicit ForwardedHeaders:KnownNetworks config, non-loopback 172.18.0.5 is NOT trusted.
        using var forwardedReq = CreateLoginRequest(loginPayload, "203.0.113.71");
        using var forwardedResp = await client.SendAsync(forwardedReq);
        Assert.Equal(HttpStatusCode.TooManyRequests, forwardedResp.StatusCode);
    }

    [Fact]
    public async Task GlobalLimiter_ExceedingLimit_Returns429WithRetryAfterAndStableCode()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("RateLimiting:Global:PermitLimit", "3");
            builder.UseSetting("RateLimiting:Global:WindowSeconds", "60");
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.30")));
            });
        });

        var token = MintAccessToken(factory, Guid.NewGuid(), "global-limit@tenant.tn", UserRole.Accountant);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        for (var i = 0; i < 3; i++)
        {
            var resp = await client.GetAsync("/api/v1/auth/me");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        var limitedResp = await client.GetAsync("/api/v1/auth/me");
        await AssertRateLimitedProblemAsync(limitedResp);
    }

    [Fact]
    public async Task GlobalLimiter_TwoAuthenticatedUsers_DoNotShareBucket()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("RateLimiting:Global:PermitLimit", "2");
            builder.UseSetting("RateLimiting:Global:WindowSeconds", "60");
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.31")));
            });
        });

        var userAToken = MintAccessToken(factory, Guid.NewGuid(), "user-a@tenant.tn", UserRole.Auditor);
        var userBToken = MintAccessToken(factory, Guid.NewGuid(), "user-b@tenant.tn", UserRole.Auditor);

        // Both users share the exact same client IP (198.51.100.31) but must partition independently by JWT sub.
        var clientA = factory.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userAToken);

        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/v1/auth/me")).StatusCode);
        await AssertRateLimitedProblemAsync(await clientA.GetAsync("/api/v1/auth/me"));

        var clientB = factory.CreateClient();
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userBToken);

        Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync("/api/v1/auth/me")).StatusCode);
        await AssertRateLimitedProblemAsync(await clientB.GetAsync("/api/v1/auth/me"));
    }

    [Fact]
    public async Task GlobalLimiter_AnonymousRequests_PartitionByForwardedIpOnlyWhenTrusted()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("RateLimiting:Global:PermitLimit", "2");
            builder.UseSetting("RateLimiting:Global:WindowSeconds", "60");
            builder.UseSetting("ForwardedHeaders:KnownNetworks:0", "172.16.0.0/12");
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("172.18.0.10")));
            });
        });

        var client = factory.CreateClient();

        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
            req.Headers.Add("X-Forwarded-For", "203.0.113.80");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using (var blockedReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me"))
        {
            blockedReq.Headers.Add("X-Forwarded-For", "203.0.113.80");
            await AssertRateLimitedProblemAsync(await client.SendAsync(blockedReq));
        }

        // Second client behind trusted nginx proxy receives its own anonymous bucket
        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me");
            req.Headers.Add("X-Forwarded-For", "203.0.113.81");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }

        using (var blockedReq2 = new HttpRequestMessage(HttpMethod.Get, "/api/v1/auth/me"))
        {
            blockedReq2.Headers.Add("X-Forwarded-For", "203.0.113.81");
            await AssertRateLimitedProblemAsync(await client.SendAsync(blockedReq2));
        }
    }

    [Fact]
    public async Task ExpensiveEndpointPolicy_ExceedingLimit_Returns429WithRetryAfterAndCode_AndIsolatesUsers()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("RateLimiting:Global:PermitLimit", "100");
            builder.UseSetting("RateLimiting:Expensive:PermitLimit", "2");
            builder.UseSetting("RateLimiting:Expensive:WindowSeconds", "60");
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuditChainVerificationService, StubAuditVerifyService>();
                services.AddScoped<IInvoicePdfService, StubPdfService>();
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.32")));
            });
        });

        var auditorAToken = MintAccessToken(factory, Guid.NewGuid(), "aud-a@tenant.tn", UserRole.Auditor);
        var auditorBToken = MintAccessToken(factory, Guid.NewGuid(), "aud-b@tenant.tn", UserRole.Auditor);

        var clientA = factory.CreateClient();
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorAToken);

        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/v1/audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync("/api/v1/audit/verify")).StatusCode);
        await AssertRateLimitedProblemAsync(await clientA.GetAsync("/api/v1/audit/verify"));

        // Different authenticated user gets their own bucket on ExpensiveEndpointPolicy
        var clientB = factory.CreateClient();
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorBToken);

        Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf")).StatusCode);
        await AssertRateLimitedProblemAsync(await clientB.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf"));
    }

    [Fact]
    public async Task ExemptEndpoints_HealthAndDevelopmentOpenApi_AreNeverRateLimited()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("RateLimiting:Global:PermitLimit", "2");
            builder.UseSetting("RateLimiting:Expensive:PermitLimit", "2");
            builder.ConfigureServices(services =>
            {
                services.AddTransient<IStartupFilter>(_ => new FakeRemoteIpStartupFilter(IPAddress.Parse("198.51.100.33")));
            });
        });

        var userToken = MintAccessToken(factory, Guid.NewGuid(), "exempt-check@tenant.tn", UserRole.Admin);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", userToken);

        // Exhaust GlobalLimiter on /api/v1/auth/me for BOTH the authenticated user and anonymous IP
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/auth/me")).StatusCode);
        }
        await AssertRateLimitedProblemAsync(await client.GetAsync("/api/v1/auth/me"));

        using var anonClient = factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync("/api/v1/auth/me")).StatusCode);
        }
        await AssertRateLimitedProblemAsync(await anonClient.GetAsync("/api/v1/auth/me"));

        // Exempt paths must never return 429 even when global bucket is exhausted
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await anonClient.GetAsync("/health/live")).StatusCode);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await anonClient.GetAsync("/health/ready")).StatusCode);
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await anonClient.GetAsync("/health")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await anonClient.GetAsync("/openapi/v1.json")).StatusCode);
        }
    }

    private static string MintAccessToken(
        WebApplicationFactory<Program> factory,
        Guid userId,
        string email,
        UserRole role)
    {
        using var scope = factory.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var user = new UserDto(userId, Guid.NewGuid(), email, role, true, DateTimeOffset.UtcNow);
        return tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
    }

    private static async Task AssertRateLimitedProblemAsync(HttpResponseMessage response)
    {
        using (response)
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.Contains("Retry-After"), "Expected Retry-After header on 429 response.");

            var retryRaw = string.Join(",", response.Headers.GetValues("Retry-After"));
            Assert.True(int.TryParse(retryRaw, out var retrySeconds) && retrySeconds >= 1);

            var json = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal(429, root.GetProperty("status").GetInt32());
            Assert.Equal("rate_limit.exceeded", root.GetProperty("code").GetString());
            Assert.True(root.TryGetProperty("traceId", out var traceIdEl) && !string.IsNullOrWhiteSpace(traceIdEl.GetString()));
            Assert.Contains("Rate limit exceeded", root.GetProperty("detail").GetString()!, StringComparison.Ordinal);
        }
    }

    private static HttpRequestMessage CreateLoginRequest(LoginRequest payload, string forwardedFor)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/auth/login")
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Add("X-Forwarded-For", forwardedFor);
        return req;
    }

    private sealed class FakeRemoteIpStartupFilter(IPAddress remoteIp) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return app =>
            {
                app.Use(async (context, middlewareNext) =>
                {
                    context.Connection.RemoteIpAddress = remoteIp;
                    await middlewareNext();
                });

                next(app);
            };
        }
    }

    private sealed class ConcurrencyBarrier
    {
        private int _entered;
        private readonly TaskCompletionSource _threeEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task EnterAndHoldAsync(CancellationToken cancellationToken)
        {
            var count = Interlocked.Increment(ref _entered);
            if (count <= 3)
            {
                if (count == 3)
                {
                    _threeEntered.TrySetResult();
                }

                await _release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            }
        }

        public Task WaitUntilThreeEnteredAsync(TimeSpan timeout) =>
            _threeEntered.Task.WaitAsync(timeout);

        public void Release() => _release.TrySetResult();
    }

    private sealed class StubAuthenticationService : IAuthenticationService
    {
        public Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new LoginResult(
                IsSuccess: false,
                AccessToken: null,
                ExpiresIn: 0,
                User: null,
                Error: "Invalid email or password."));
        }
    }

    private sealed class BarrierStubAuthenticationService : IAuthenticationService
    {
        private readonly ConcurrencyBarrier _barrier;

        public BarrierStubAuthenticationService(ConcurrencyBarrier barrier) => _barrier = barrier;

        public async Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            await _barrier.EnterAndHoldAsync(cancellationToken).ConfigureAwait(false);
            return new LoginResult(
                IsSuccess: false,
                AccessToken: null,
                ExpiresIn: 0,
                User: null,
                Error: "Invalid email or password.");
        }
    }

    private sealed class StubAuditVerifyService : IAuditChainVerificationService
    {
        public Task<AuditChainVerificationResult> VerifyCurrentTenantAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new AuditChainVerificationResult(
                Guid.NewGuid(),
                true,
                1,
                1,
                1,
                new string('a', 64),
                null,
                null));
    }

    private sealed class StubPdfService : IInvoicePdfService
    {
        public Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult<GeneratedInvoicePdfDto?>(new GeneratedInvoicePdfDto(
                "FAC-2026-000001",
                "FAC-2026-000001.pdf",
                System.Text.Encoding.ASCII.GetBytes("%PDF-1.4\n%%EOF\n")));
    }
}
