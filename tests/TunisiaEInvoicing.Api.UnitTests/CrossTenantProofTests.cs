namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class CrossTenantProofTests : IDisposable
{
    private readonly RSA _testRsa;
    private readonly string _privateKeyPem;
    private readonly WebApplicationFactory<Program> _factory;

    public CrossTenantProofTests()
    {
        _testRsa = RSA.Create(2048);
        _privateKeyPem = _testRsa.ExportRSAPrivateKeyPem();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=54329;Database=dummy_unreachable;Username=postgres;Password=dummy;Timeout=1;Command Timeout=1;");
            builder.UseSetting("Database:ApplyMigrationsOnStartup", "false");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", _privateKeyPem);
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        _testRsa.Dispose();
    }

    private sealed class TestHostEnv(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "CrossTenantProofTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    private string GenerateToken(Guid tenantId, UserRole role)
    {
        using var scope = _factory.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();

        var user = new UserDto(
            Id: Guid.NewGuid(),
            TenantId: tenantId,
            Email: $"user-{tenantId:N}@tenant.local",
            Role: role,
            IsActive: true,
            CreatedAt: DateTimeOffset.UtcNow);

        return tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task TenantEcho_GetRequest_ResolvesTenantStrictlyFromToken_IgnoringConflictingHeaderAndQuery()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tokenA = GenerateToken(tenantA, UserRole.Admin);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantB.ToString());

        var response = await client.GetAsync($"/api/v1/verification/tenant-echo?tenant_id={tenantB}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(tenantA, root.GetProperty("resolvedTenantId").GetGuid());
        Assert.Equal(tenantB.ToString(), root.GetProperty("ignoredHeaderTenant").GetString());
        Assert.Equal(tenantB.ToString(), root.GetProperty("ignoredQueryTenant").GetString());
    }

    [Fact]
    public async Task TenantEcho_PostRequest_ResolvesTenantStrictlyFromToken_IgnoringConflictingHeaderQueryAndBody()
    {
        var tenantA = Guid.NewGuid();
        var tenantB = Guid.NewGuid();
        var tokenA = GenerateToken(tenantA, UserRole.Admin);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", tenantB.ToString());

        var body = new ConflictingTenantBody(tenantB, "sensitive-data-for-tenant-b");

        var response = await client.PostAsJsonAsync($"/api/v1/verification/tenant-echo?tenant_id={tenantB}", body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(tenantA, root.GetProperty("resolvedTenantId").GetGuid());
        Assert.Equal(tenantB.ToString(), root.GetProperty("ignoredHeaderTenant").GetString());
        Assert.Equal(tenantB.ToString(), root.GetProperty("ignoredQueryTenant").GetString());
        Assert.Equal(tenantB, root.GetProperty("ignoredBodyTenant").GetGuid());
    }

    [Fact]
    public async Task MeEndpoint_ReturnsTenantIdFromValidatedToken()
    {
        var tenantA = Guid.NewGuid();
        var tokenA = GenerateToken(tenantA, UserRole.Accountant);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var response = await client.GetAsync("/api/v1/auth/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(tenantA.ToString(), root.GetProperty("tenantId").GetString());
        Assert.Equal("Accountant", root.GetProperty("role").GetString());
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Production")]
    public void ClaimsTenantContext_AuthenticatedPrincipal_WithMissingTenantClaim_NeverFallsBackToDevTenant(string envName)
    {
        var identity = new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString())], "Bearer");
        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var tenantContext = new ClaimsTenantContext(accessor, new TestHostEnv(envName));

        var ex = Assert.Throws<InvalidOperationException>(() => _ = tenantContext.CurrentTenantId);
        Assert.Contains("missing or invalid 'tenant_id' claim", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Development", "not-a-guid")]
    [InlineData("Development", "")]
    [InlineData("Development", "00000000-0000-0000-0000-000000000000")]
    [InlineData("Production", "not-a-guid")]
    [InlineData("Production", "")]
    [InlineData("Production", "00000000-0000-0000-0000-000000000000")]
    public void ClaimsTenantContext_AuthenticatedPrincipal_WithInvalidTenantClaim_NeverFallsBackToDevTenant(string envName, string invalidTenantValue)
    {
        var identity = new ClaimsIdentity(
        [
            new Claim("sub", Guid.NewGuid().ToString()),
            new Claim("tenant_id", invalidTenantValue)
        ], "Bearer");
        var httpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        var accessor = new HttpContextAccessor { HttpContext = httpContext };

        var tenantContext = new ClaimsTenantContext(accessor, new TestHostEnv(envName));

        var ex = Assert.Throws<InvalidOperationException>(() => _ = tenantContext.CurrentTenantId);
        Assert.Contains("missing or invalid 'tenant_id' claim", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ClaimsTenantContext_UnauthenticatedRequest_FallsBackInDevelopment_AndFailsClosedInProduction()
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };

        var devContext = new ClaimsTenantContext(accessor, new TestHostEnv(Environments.Development));
        Assert.Equal(DevTenantContext.DefaultTenantId, devContext.CurrentTenantId);

        var prodContext = new ClaimsTenantContext(accessor, new TestHostEnv(Environments.Production));
        Assert.Throws<InvalidOperationException>(() => _ = prodContext.CurrentTenantId);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task AuthenticatedHttpRequest_InDevelopment_WithInvalidTenantClaim_Returns401AndNeverFallsBackToDevTenant(string badTenantClaim)
    {
        var key = new RsaSecurityKey(_testRsa) { KeyId = "tunisia-einvoicing-key-1" };
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "tunisia-einvoicing-api",
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = Guid.NewGuid().ToString(),
                ["tenant_id"] = badTenantClaim,
                ["role"] = "Admin"
            }
        };
        var invalidTenantToken = new JsonWebTokenHandler().CreateToken(descriptor);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", invalidTenantToken);

        var response = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UnauthenticatedRequest_InProductionEnvironment_DoesNotFallBackToDevTenant()
    {
        using var prodFactory = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", _privateKeyPem);
        });

        var client = prodFactory.CreateClient();

        var response = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
