namespace TunisiaEInvoicing.MockTtnGateway.IntegrationTests;

using System;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

internal class MockTtnGatewayWebApplicationFactory : WebApplicationFactory<TunisiaEInvoicing.MockTtnGateway.Program>
{
    public const string DefaultApiKeyEnvVarName = "TEST_MOCK_TTN_API_KEY";
    public const string DefaultApiKey = "mock-ttn-test-api-key-super-secret-value";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        Environment.SetEnvironmentVariable(DefaultApiKeyEnvVarName, DefaultApiKey);
        builder.UseEnvironment("Testing");
        builder.UseSetting("MockTtn:Auth:ApiKeyEnvironmentVariable", DefaultApiKeyEnvVarName);
    }
}

internal static class MockTtnGatewayTestFactory
{
    internal static MockTtnGatewayWebApplicationFactory Create(Action<IWebHostBuilder>? configureBuilder = null)
        => new ConfiguredMockTtnGatewayWebApplicationFactory(configureBuilder);

    private sealed class ConfiguredMockTtnGatewayWebApplicationFactory(
        Action<IWebHostBuilder>? configureBuilder) : MockTtnGatewayWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            configureBuilder?.Invoke(builder);
        }
    }
}

internal sealed class MutableTestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtc;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void AdvanceBy(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    public void SetUtcNow(DateTimeOffset utcNow) => _utcNow = utcNow;
}
