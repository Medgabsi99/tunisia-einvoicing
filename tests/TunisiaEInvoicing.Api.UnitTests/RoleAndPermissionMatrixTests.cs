namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class RoleAndPermissionMatrixTests : IDisposable
{
    private readonly RSA _testRsa;
    private readonly string _privateKeyPem;
    private readonly WebApplicationFactory<Program> _factory;

    public RoleAndPermissionMatrixTests()
    {
        _testRsa = RSA.Create(2048);
        _privateKeyPem = _testRsa.ExportRSAPrivateKeyPem();

        _factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", _privateKeyPem);
        });
    }

    public void Dispose()
    {
        _factory.Dispose();
        _testRsa.Dispose();
    }

    private string GenerateToken(UserRole role, DateTimeOffset? now = null)
    {
        using var scope = _factory.Services.CreateScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();

        var user = new UserDto(
            Id: Guid.NewGuid(),
            TenantId: Guid.NewGuid(),
            Email: $"user-{role.ToString().ToLowerInvariant()}@matrix.local",
            Role: role,
            IsActive: true,
            CreatedAt: DateTimeOffset.UtcNow);

        return tokenService.GenerateAccessToken(user, Guid.NewGuid(), now ?? DateTimeOffset.UtcNow);
    }

    private static string CreateSignedTokenWithCustomClaims(
        RSA rsaKey,
        string issuer = "tunisia-einvoicing",
        string audience = "tunisia-einvoicing-api",
        DateTime? expiresUtc = null,
        Dictionary<string, object>? customClaims = null)
    {
        var key = new RsaSecurityKey(rsaKey) { KeyId = "tunisia-einvoicing-key-1" };
        var signingCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256);

        var claims = customClaims ?? new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(),
            ["tenant_id"] = Guid.NewGuid().ToString(),
            ["role"] = "Admin"
        };

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = DateTime.UtcNow.AddMinutes(-5),
            Expires = expiresUtc ?? DateTime.UtcNow.AddMinutes(15),
            SigningCredentials = signingCredentials,
            Claims = claims
        };

        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    private static void AssertProblemDetailsWithoutInternals(string json, int expectedStatus, string expectedTitle)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedTitle, root.GetProperty("title").GetString());

        Assert.DoesNotContain("IDX", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", json, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    // Admin permissions (all 5 granted)
    [InlineData("POST", "/api/v1/verification/permissions/invoice-create", UserRole.Admin, HttpStatusCode.OK)]
    [InlineData("POST", "/api/v1/verification/permissions/invoice-issue", UserRole.Admin, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/invoice-read", UserRole.Admin, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/audit-read", UserRole.Admin, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/user-manage", UserRole.Admin, HttpStatusCode.OK)]
    // Accountant permissions (invoicing granted, audit & users denied)
    [InlineData("POST", "/api/v1/verification/permissions/invoice-create", UserRole.Accountant, HttpStatusCode.OK)]
    [InlineData("POST", "/api/v1/verification/permissions/invoice-issue", UserRole.Accountant, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/invoice-read", UserRole.Accountant, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/audit-read", UserRole.Accountant, HttpStatusCode.Forbidden)]
    [InlineData("GET", "/api/v1/verification/permissions/user-manage", UserRole.Accountant, HttpStatusCode.Forbidden)]
    // Auditor permissions (invoice read & audit granted, creation & issue & users denied)
    [InlineData("POST", "/api/v1/verification/permissions/invoice-create", UserRole.Auditor, HttpStatusCode.Forbidden)]
    [InlineData("POST", "/api/v1/verification/permissions/invoice-issue", UserRole.Auditor, HttpStatusCode.Forbidden)]
    [InlineData("GET", "/api/v1/verification/permissions/invoice-read", UserRole.Auditor, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/audit-read", UserRole.Auditor, HttpStatusCode.OK)]
    [InlineData("GET", "/api/v1/verification/permissions/user-manage", UserRole.Auditor, HttpStatusCode.Forbidden)]
    public async Task RolePermissionMatrix_ReturnsExpectedStatusCode(
        string method,
        string endpoint,
        UserRole role,
        HttpStatusCode expectedStatusCode)
    {
        var token = GenerateToken(role);
        var client = _factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.SendAsync(request);

        Assert.Equal(expectedStatusCode, response.StatusCode);

        if (expectedStatusCode == HttpStatusCode.Forbidden)
        {
            Assert.NotNull(response.Content.Headers.ContentType);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType);

            var json = await response.Content.ReadAsStringAsync();
            AssertProblemDetailsWithoutInternals(json, 403, "Forbidden");
        }
    }

    [Fact]
    public async Task AnonymousRequest_ToProtectedEndpoint_Returns401WithWwwAuthenticateAndProblemDetails()
    {
        var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.Contains("WWW-Authenticate"), "Missing WWW-Authenticate header on 401 response.");
        var wwwAuth = response.Headers.WwwAuthenticate.ToString();
        Assert.StartsWith("Bearer", wwwAuth, StringComparison.OrdinalIgnoreCase);

        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        AssertProblemDetailsWithoutInternals(json, 401, "Unauthorized");
    }

    [Fact]
    public async Task TamperedToken_Returns401Unauthorized_WithWwwAuthenticateAndProblemDetails()
    {
        var validToken = GenerateToken(UserRole.Admin);
        var parts = validToken.Split('.');
        Assert.Equal(3, parts.Length);

        var tamperedSignature = parts[2].Length > 5
            ? string.Concat(parts[2].AsSpan(0, parts[2].Length - 5), "ABCDE")
            : "INVALID_SIG";
        var tamperedToken = $"{parts[0]}.{parts[1]}.{tamperedSignature}";

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tamperedToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.Contains("WWW-Authenticate"));
        Assert.Contains("invalid_token", response.Headers.WwwAuthenticate.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        AssertProblemDetailsWithoutInternals(json, 401, "Unauthorized");
    }

    [Fact]
    public async Task ExpiredToken_Returns401Unauthorized_WithWwwAuthenticateAndProblemDetails()
    {
        var expiredToken = GenerateToken(UserRole.Admin, now: DateTimeOffset.UtcNow.AddHours(-2));

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", expiredToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.Contains("WWW-Authenticate"));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        AssertProblemDetailsWithoutInternals(json, 401, "Unauthorized");
    }

    [Fact]
    public async Task WrongAudienceToken_SignedWithTrustedKey_Returns401Unauthorized()
    {
        // Signed with the SAME trusted RSA key, valid issuer & lifetime, ONLY audience is wrong
        var wrongAudienceToken = CreateSignedTokenWithCustomClaims(_testRsa, audience: "wrong-audience");

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongAudienceToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.Contains("WWW-Authenticate"));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var json = await response.Content.ReadAsStringAsync();
        AssertProblemDetailsWithoutInternals(json, 401, "Unauthorized");
    }

    [Fact]
    public async Task WrongIssuerToken_SignedWithTrustedKey_Returns401Unauthorized()
    {
        var wrongIssuerToken = CreateSignedTokenWithCustomClaims(_testRsa, issuer: "wrong-issuer");

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", wrongIssuerToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UnsignedNoneAlgorithmToken_Returns401Unauthorized()
    {
        var headerJson = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var payloadJson = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            sub = Guid.NewGuid().ToString(),
            tenant_id = Guid.NewGuid().ToString(),
            role = "Admin",
            iss = "tunisia-einvoicing",
            aud = "tunisia-einvoicing-api",
            nbf = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds(),
            exp = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds()
        })));
        var noneToken = $"{headerJson}.{payloadJson}.";

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", noneToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UntrustedSignerToken_Returns401Unauthorized()
    {
        using var untrustedRsa = RSA.Create(2048);
        var untrustedToken = CreateSignedTokenWithCustomClaims(untrustedRsa);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", untrustedToken);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenMissingTenantClaim_Returns401Unauthorized()
    {
        var claimsWithoutTenant = new Dictionary<string, object>
        {
            ["sub"] = Guid.NewGuid().ToString(),
            ["role"] = "Admin"
        };
        var token = CreateSignedTokenWithCustomClaims(_testRsa, customClaims: claimsWithoutTenant);

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/v1/verification/permissions/invoice-read");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task FallbackPolicy_DefaultDeny_AppliesToEndpointWithoutExplicitPolicy()
    {
        // Endpoint /api/v1/verification/no-policy does NOT call .RequireAuthorization()
        var client = _factory.CreateClient();

        // 1. Anonymous request MUST be denied with 401
        var unauthenticatedResponse = await client.GetAsync("/api/v1/verification/no-policy");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponse.StatusCode);

        // 2. Authenticated request MUST succeed with 200
        var token = GenerateToken(UserRole.Auditor);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var authenticatedResponse = await client.GetAsync("/api/v1/verification/no-policy");
        Assert.Equal(HttpStatusCode.OK, authenticatedResponse.StatusCode);
    }

    [Theory]
    [InlineData(UserRole.Admin, "Admin")]
    [InlineData(UserRole.Accountant, "Accountant")]
    [InlineData(UserRole.Auditor, "Auditor")]
    public async Task LoginEndpoint_SerializesUserRoleAsString_MatchingOpenApiAndClaims(UserRole role, string expectedRoleText)
    {
        using var loginFactory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", _privateKeyPem);
            builder.ConfigureServices(services =>
            {
                services.AddScoped<IAuthenticationService>(_ => new StubLoginRoleService(role));
            });
        });

        var client = loginFactory.CreateClient();
        var response = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { email = "role-check@tenant.tn", password = "irrelevant-stub-password" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rawJson = await response.Content.ReadAsStringAsync();

        using var doc = JsonDocument.Parse(rawJson);
        var roleElement = doc.RootElement.GetProperty("user").GetProperty("role");
        Assert.Equal(JsonValueKind.String, roleElement.ValueKind);
        Assert.Equal(expectedRoleText, roleElement.GetString());
    }

    private sealed class StubLoginRoleService(UserRole role) : IAuthenticationService
    {
        public System.Threading.Tasks.Task<LoginResult> LoginAsync(
            LoginCommand command,
            System.Threading.CancellationToken cancellationToken = default)
        {
            var user = new UserDto(
                Guid.NewGuid(),
                Guid.NewGuid(),
                command.Email,
                role,
                true,
                DateTimeOffset.UtcNow);
            return System.Threading.Tasks.Task.FromResult(
                new LoginResult(true, "stub.jwt.token", 3600, user, null));
        }
    }
}
