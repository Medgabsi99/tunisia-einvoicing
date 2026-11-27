namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class StartupAndEnvironmentGuardTests
{
    private sealed class CapturingLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void HostStartup_ProductionOrStagingWithoutSigningKey_FailsAtStartupBeforeServingRequests(string envName)
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", string.Empty);
        });

        // Accessing factory.Server / CreateClient forces host startup before any HTTP request is dispatched.
        var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.Server);
        Assert.Contains("JWT signing key material is missing", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task HostStartup_DevelopmentOrTestingWithoutSigningKey_StartsWithEphemeralKeyAndLogsWarning(string envName)
    {
        var sink = new CapturingLogSink();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", string.Empty);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
            });
        });

        var client = factory.CreateClient();
        var liveResponse = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);

        Assert.Contains(
            sink.Events,
            e => e.Level == LogEventLevel.Warning
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains("ephemeral in-memory RSA key", StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(envName, StringComparison.Ordinal));
    }

    public static IEnumerable<object[]> AllVerificationRoutes()
    {
        yield return ["POST", "/api/v1/verification/permissions/invoice-create"];
        yield return ["POST", "/api/v1/verification/permissions/invoice-issue"];
        yield return ["GET", "/api/v1/verification/permissions/invoice-read"];
        yield return ["GET", "/api/v1/verification/permissions/audit-read"];
        yield return ["GET", "/api/v1/verification/permissions/user-manage"];
        yield return ["GET", "/api/v1/verification/no-policy"];
        yield return ["GET", "/api/v1/verification/tenant-echo"];
        yield return ["POST", "/api/v1/verification/tenant-echo"];
        yield return ["GET", $"/api/v1/verification/users/{Guid.NewGuid()}"];
        yield return ["POST", $"/api/v1/verification/users/{Guid.NewGuid()}/deactivate"];
    }

    [Theory]
    [MemberData(nameof(AllVerificationRoutes))]
    public async Task ProductionEnvironment_EveryVerificationRoute_Returns404EvenWithValidAdminToken(string method, string route)
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "prod-admin@tunisia.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();

        // 1. Authenticated Admin request must return 404 (not mapped in Production)
        using var authReq = new HttpRequestMessage(new HttpMethod(method), route);
        authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        if (method == "POST")
        {
            authReq.Content = JsonContent.Create(new { payload = "probe" });
        }
        var authResp = await client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.NotFound, authResp.StatusCode);

        // 2. Anonymous request hits FallbackPolicy default-deny (401) rather than leaking route 404s
        using var anonReq = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            anonReq.Content = JsonContent.Create(new { payload = "probe" });
        }
        var anonResp = await client.SendAsync(anonReq);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);
    }

    [Fact]
    public async Task ProductionEnvironment_AuthMeEndpoint_RemainsActive()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var tenantId = Guid.NewGuid();
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var user = new UserDto(Guid.NewGuid(), tenantId, "prod-user@tunisia.tn", UserRole.Auditor, true, DateTimeOffset.UtcNow);
            token = tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();

        var unauthResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var authResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
    }

    [Fact]
    public void ProductionHost_JwtBearerOptions_EnforcesLifetimeValidationWithoutOverride()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var options = factory.Services
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(options.TokenValidationParameters.ValidateLifetime);
        Assert.True(options.TokenValidationParameters.RequireExpirationTime);
        Assert.Null(options.TokenValidationParameters.LifetimeValidator);
        Assert.True(options.TimeProvider is null || ReferenceEquals(options.TimeProvider, TimeProvider.System));
    }
}
