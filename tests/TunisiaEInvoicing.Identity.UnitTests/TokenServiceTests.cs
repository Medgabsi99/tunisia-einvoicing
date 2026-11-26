namespace TunisiaEInvoicing.Identity.UnitTests;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Services;
using Xunit;

public sealed class TokenServiceTests : IDisposable
{
    private readonly RSA _primaryRsa;
    private readonly RSA _secondaryRsa;
    private readonly TokenService _tokenService;
    private readonly UserDto _testUser;

    public TokenServiceTests()
    {
        _primaryRsa = RSA.Create(2048);
        _secondaryRsa = RSA.Create(2048);
        _tokenService = new TokenService(_primaryRsa, "tunisia-einvoicing", "tunisia-einvoicing-api", 15);
        _testUser = new UserDto(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            Guid.Parse("22222222-2222-2222-2222-222222222222"),
            "accountant@test.tn",
            UserRole.Accountant,
            true,
            DateTimeOffset.UtcNow);
    }

    private sealed class MockHostEnv(string env) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = env;
        public string ApplicationName { get; set; } = "TokenServiceTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public void Constructor_NullHostEnvironment_ThrowsArgumentNullException()
    {
        var config = new ConfigurationBuilder().Build();
        Assert.Throws<ArgumentNullException>(() => new TokenService(config, null!, NullLogger<TokenService>.Instance));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Constructor_ProductionOrStagingWithoutKey_ThrowsInvalidOperationException(string envName)
    {
        var config = new ConfigurationBuilder().Build();
        var env = new MockHostEnv(envName);

        var ex = Assert.Throws<InvalidOperationException>(() => new TokenService(config, env, NullLogger<TokenService>.Instance));
        Assert.Contains("JWT signing key material is missing", ex.Message);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void Constructor_DevelopmentOrTestingWithoutKey_GeneratesEphemeralKey(string envName)
    {
        var config = new ConfigurationBuilder().Build();
        var env = new MockHostEnv(envName);

        using var service = new TokenService(config, env, NullLogger<TokenService>.Instance);
        var token = service.GenerateAccessToken(_testUser, Guid.NewGuid(), DateTimeOffset.UtcNow);

        Assert.NotNull(token);
        Assert.NotEmpty(token);
    }

    [Fact]
    public void Constructor_UndersizedKey_ThrowsException()
    {
        using var smallRsa = RSA.Create(1024);
        var ex = Assert.Throws<ArgumentException>(() => new TokenService(smallRsa, "tunisia-einvoicing", "tunisia-einvoicing-api", 15));
        Assert.Contains("at least 2048 bits", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(61)]
    [InlineData(100)]
    public void Constructor_OutOfRangeExpiration_ThrowsException(int minutes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TokenService(_primaryRsa, "tunisia-einvoicing", "tunisia-einvoicing-api", minutes));
    }

    [Fact]
    public void ExpirationSeconds_ReturnsConfiguredSeconds()
    {
        using var service = new TokenService(_primaryRsa, "tunisia-einvoicing", "tunisia-einvoicing-api", 30);
        Assert.Equal(1800, service.ExpirationSeconds);
    }

    [Fact]
    public async Task ValidateTokenAsync_ValidToken_ReturnsValidResultWithSingleRoleClaim()
    {
        var now = DateTimeOffset.UtcNow;
        var jti = Guid.NewGuid();

        var token = _tokenService.GenerateAccessToken(_testUser, jti, now);
        Assert.NotNull(token);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.True(result.IsValid);
        Assert.Equal(_testUser.Id, result.UserId);
        Assert.Equal(_testUser.TenantId, result.TenantId);
        Assert.Equal(_testUser.Email, result.Email);
        Assert.Equal(_testUser.Role.ToString(), result.Role);
        Assert.Null(result.Error);
    }

    [Fact]
    public async Task ValidateTokenAsync_ExpiredToken_ReturnsInvalidResult()
    {
        var pastNow = DateTimeOffset.UtcNow.AddMinutes(-30);
        var token = _tokenService.GenerateAccessToken(_testUser, Guid.NewGuid(), pastNow);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("Lifetime validation failed", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_NotYetValidToken_ReturnsInvalidResult()
    {
        var futureNow = DateTimeOffset.UtcNow.AddMinutes(30);

        var handler = new JsonWebTokenHandler();
        var key = new RsaSecurityKey(_primaryRsa);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "tunisia-einvoicing-api",
            NotBefore = futureNow.UtcDateTime,
            Expires = futureNow.AddMinutes(15).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = _testUser.Id.ToString(),
                ["tenant_id"] = _testUser.TenantId.ToString(),
                [JwtRegisteredClaimNames.Email] = _testUser.Email,
                ["role"] = _testUser.Role.ToString()
            },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        };

        var token = handler.CreateToken(descriptor);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("Lifetime validation failed", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_WrongIssuer_ReturnsInvalidResult()
    {
        var handler = new JsonWebTokenHandler();
        var key = new RsaSecurityKey(_primaryRsa);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "untrusted-foreign-issuer",
            Audience = "tunisia-einvoicing-api",
            Expires = DateTime.UtcNow.AddMinutes(15),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = _testUser.Id.ToString(),
                ["tenant_id"] = _testUser.TenantId.ToString(),
                ["role"] = _testUser.Role.ToString()
            },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        };

        var token = handler.CreateToken(descriptor);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("Issuer", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_WrongAudience_ReturnsInvalidResult()
    {
        var handler = new JsonWebTokenHandler();
        var key = new RsaSecurityKey(_primaryRsa);
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "wrong-target-api",
            Expires = DateTime.UtcNow.AddMinutes(15),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = _testUser.Id.ToString(),
                ["tenant_id"] = _testUser.TenantId.ToString(),
                ["role"] = _testUser.Role.ToString()
            },
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        };

        var token = handler.CreateToken(descriptor);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("Audience", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_WrongSignature_ReturnsInvalidResult()
    {
        var otherTokenService = new TokenService(_secondaryRsa, "tunisia-einvoicing", "tunisia-einvoicing-api", 15);
        var token = otherTokenService.GenerateAccessToken(_testUser, Guid.NewGuid(), DateTimeOffset.UtcNow);

        var result = await _tokenService.ValidateTokenAsync(token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("signature", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_TamperedClaims_ReturnsInvalidResult()
    {
        var token = _tokenService.GenerateAccessToken(_testUser, Guid.NewGuid(), DateTimeOffset.UtcNow);

        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);

        // Decode payload
        var payloadBytes = Base64UrlEncoder.DecodeBytes(parts[1]);
        var payloadJson = Encoding.UTF8.GetString(payloadBytes);

        // Tamper role from Accountant to Admin
        var tamperedJson = payloadJson.Replace("Accountant", "Admin", StringComparison.Ordinal);
        var tamperedEncodedPayload = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(tamperedJson));

        // Reassemble with original signature
        var tamperedToken = $"{parts[0]}.{tamperedEncodedPayload}.{parts[2]}";

        var result = await _tokenService.ValidateTokenAsync(tamperedToken);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
        Assert.Contains("signature", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ValidateTokenAsync_AlgNone_ReturnsInvalidResult()
    {
        // Unsigned token with alg "none"
        var header = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes("{\"alg\":\"none\",\"typ\":\"JWT\"}"));
        var payloadObj = new Dictionary<string, object>
        {
            ["iss"] = "tunisia-einvoicing",
            ["aud"] = "tunisia-einvoicing-api",
            ["sub"] = _testUser.Id.ToString(),
            ["tenant_id"] = _testUser.TenantId.ToString(),
            ["role"] = "Admin",
            ["exp"] = DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds()
        };
        var payload = Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObj)));
        var unsignedToken = $"{header}.{payload}.";

        var result = await _tokenService.ValidateTokenAsync(unsignedToken);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public async Task ValidateTokenAsync_AlgorithmSubstitution_ReturnsInvalidResult()
    {
        // Forging an HS256 token using the RSA public key bytes as HMAC secret (classic key-confusion vulnerability)
        var rsaPublicKeyBytes = _primaryRsa.ExportSubjectPublicKeyInfo();
        var hmacKey = new SymmetricSecurityKey(rsaPublicKeyBytes);

        var handler = new JsonWebTokenHandler();
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = "tunisia-einvoicing",
            Audience = "tunisia-einvoicing-api",
            Expires = DateTime.UtcNow.AddMinutes(15),
            Claims = new Dictionary<string, object>
            {
                [JwtRegisteredClaimNames.Sub] = _testUser.Id.ToString(),
                ["tenant_id"] = _testUser.TenantId.ToString(),
                ["role"] = _testUser.Role.ToString()
            },
            SigningCredentials = new SigningCredentials(hmacKey, SecurityAlgorithms.HmacSha256)
        };

        var hs256Token = handler.CreateToken(descriptor);

        var result = await _tokenService.ValidateTokenAsync(hs256Token);

        Assert.False(result.IsValid);
        Assert.NotNull(result.Error);
    }

    public void Dispose()
    {
        _primaryRsa.Dispose();
        _secondaryRsa.Dispose();
    }
}
