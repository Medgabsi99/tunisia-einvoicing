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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class RateLimitingAndHealthCheckTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RateLimitingAndHealthCheckTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService, StubAuthenticationService>();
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
}
