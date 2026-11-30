namespace TunisiaEInvoicing.Api.UnitTests;

using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

public sealed class HealthCheckTests : IClassFixture<ApiUnitTestWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public HealthCheckTests(ApiUnitTestWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task LivenessProbe_Returns200Healthy_WithoutCheckingExternalDependencies()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync();
        Assert.Equal("Healthy", content);
    }

    [Fact]
    public async Task ReadinessProbe_Returns503ServiceUnavailable_WhenDatabaseIsDown()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
