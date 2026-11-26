namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Xunit;

public sealed class SecurityHeadersTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SecurityHeadersTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
        });
    }

    [Fact]
    public async Task ResponseHeaders_ContainRequiredSecurityHardeningHeaders_AndNoServerHeader()
    {
        var client = _factory.CreateClient();

        // 1. Check 200 root response
        var okResponse = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, okResponse.StatusCode);
        AssertSecurityHeaders(okResponse);

        // 2. Check 401 unauthorized response also includes security headers
        var unauthResponse = await client.GetAsync("/api/v1/verification/permissions/invoice-read");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResponse.StatusCode);
        AssertSecurityHeaders(unauthResponse);
    }

    [Fact]
    public async Task HttpOnlyHost_DoesNotLogFailedToDetermineHttpsPortWarning()
    {
        var sink = new CapturingLogSink();
        using var logFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
            });
        });

        var client = logFactory.CreateClient();
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        Assert.NotEmpty(sink.Events);
        Assert.DoesNotContain(
            sink.Events,
            e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("Failed to determine the https port", StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var ctoValues));
        Assert.Equal("nosniff", ctoValues.Single());

        Assert.True(response.Headers.TryGetValues("X-Frame-Options", out var xfoValues));
        Assert.Equal("DENY", xfoValues.Single());

        Assert.True(response.Headers.TryGetValues("Referrer-Policy", out var rpValues));
        Assert.Equal("strict-origin-when-cross-origin", rpValues.Single());

        Assert.True(response.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
        Assert.Equal("default-src 'none'; frame-ancestors 'none'", cspValues.Single());

        Assert.False(response.Headers.Contains("Server"), "Kestrel Server header must not be emitted.");
    }

    private sealed class CapturingLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
