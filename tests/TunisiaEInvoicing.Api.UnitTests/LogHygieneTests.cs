namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class LogHygieneTests
{
    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent)
        {
            Events.Add(logEvent);
        }
    }

    [Fact]
    public async Task Logging_DoesNotExposePasswords_Tokens_OrAuthorizationHeaders()
    {
        var sink = new InMemoryLogSink();
        const string secretPassword = "SuperSecretPassword#2026!";

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddScoped<IAuthenticationService, StubAuthServiceForLogTest>();
            });
        });

        var client = factory.CreateClient();

        // 1. Perform login request containing the raw secret password
        var loginPayload = new LoginRequest("audit-user@example.com", secretPassword);
        var loginResponse = await client.PostAsJsonAsync("/api/v1/auth/login", loginPayload);
        Assert.True(loginResponse.IsSuccessStatusCode);

        var loginResult = await loginResponse.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(loginResult);
        var rawJwtToken = loginResult.AccessToken;
        Assert.False(string.IsNullOrWhiteSpace(rawJwtToken));

        // 2. Perform authenticated request containing the Authorization header
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", rawJwtToken);
        var meResponse = await client.GetAsync("/api/v1/auth/me");
        Assert.True(meResponse.IsSuccessStatusCode);

        // 3. Ensure Serilog captured both request logs (non-vacuous check)
        Assert.NotEmpty(sink.Events);
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/login", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/me", StringComparison.Ordinal));

        // 4. Inspect Serilog captured log events for sensitive data leaks
        foreach (var logEvent in sink.Events)
        {
            var message = logEvent.RenderMessage(CultureInfo.InvariantCulture);

            Assert.DoesNotContain(secretPassword, message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawJwtToken, message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($"Bearer {rawJwtToken}", message, StringComparison.OrdinalIgnoreCase);

            CheckProperties(logEvent.Properties, secretPassword, rawJwtToken);
        }
    }

    private static void CheckProperties(
        IReadOnlyDictionary<string, LogEventPropertyValue> properties,
        string secretPassword,
        string rawJwtToken)
    {
        foreach (var (key, value) in properties)
        {
            var valueStr = value.ToString();

            Assert.DoesNotContain(secretPassword, valueStr, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(rawJwtToken, valueStr, StringComparison.OrdinalIgnoreCase);

            if (string.Equals(key, "Password", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Token", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "AccessToken", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("***REDACTED***", valueStr, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private sealed class StubAuthServiceForLogTest : IAuthenticationService
    {
        private readonly ITokenService _tokenService;

        public StubAuthServiceForLogTest(ITokenService tokenService)
        {
            _tokenService = tokenService;
        }

        public Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
        {
            var user = new UserDto(
                Id: Guid.NewGuid(),
                TenantId: Guid.NewGuid(),
                Email: command.Email,
                Role: UserRole.Admin,
                IsActive: true,
                CreatedAt: DateTimeOffset.UtcNow);

            var token = _tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);

            return Task.FromResult(new LoginResult(
                IsSuccess: true,
                AccessToken: token,
                ExpiresIn: _tokenService.ExpirationSeconds,
                User: user,
                Error: null));
        }
    }
}
