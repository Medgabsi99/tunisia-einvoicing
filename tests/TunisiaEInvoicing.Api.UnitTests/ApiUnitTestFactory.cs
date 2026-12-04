namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

public class ApiUnitTestWebApplicationFactory : WebApplicationFactory<Program>
{
    public const string DummyConnectionString =
        "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("ConnectionStrings:DefaultConnection", DummyConnectionString);
        builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
        builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "false");
        builder.UseSetting("Submission:Worker:Enabled", "false");
    }
}

internal static class ApiUnitTestFactory
{
    internal static ApiUnitTestWebApplicationFactory Create(Action<IWebHostBuilder>? configureBuilder = null)
        => new ConfiguredApiUnitTestWebApplicationFactory(configureBuilder);

    internal static WebApplicationFactory<Program> CreateWithUnconfiguredSubmissionDefaults(
        Action<IWebHostBuilder>? configureBuilder = null)
        => new UnconfiguredSubmissionWebApplicationFactory(configureBuilder);

    private sealed class ConfiguredApiUnitTestWebApplicationFactory(
        Action<IWebHostBuilder>? configureBuilder) : ApiUnitTestWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            configureBuilder?.Invoke(builder);
        }
    }

    private sealed class UnconfiguredSubmissionWebApplicationFactory(
        Action<IWebHostBuilder>? configureBuilder) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ConnectionStrings:DefaultConnection", ApiUnitTestWebApplicationFactory.DummyConnectionString);
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "false");
            // Submission:Worker:Enabled intentionally omitted to test code default = false across environments.
            configureBuilder?.Invoke(builder);
        }
    }

    internal static WebApplicationFactory<TunisiaEInvoicing.MockTtnGateway.Program> CreateMockTtnGateway(
        Action<IWebHostBuilder>? configureBuilder = null)
        => new ConfiguredMockTtnGatewayWebApplicationFactory(configureBuilder);

    private sealed class ConfiguredMockTtnGatewayWebApplicationFactory(
        Action<IWebHostBuilder>? configureBuilder) : WebApplicationFactory<TunisiaEInvoicing.MockTtnGateway.Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseEnvironment("Testing");
            configureBuilder?.Invoke(builder);
        }
    }
}
