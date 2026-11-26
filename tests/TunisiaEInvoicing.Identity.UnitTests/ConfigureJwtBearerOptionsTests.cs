namespace TunisiaEInvoicing.Identity.UnitTests;

using System;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Services;
using Xunit;

public sealed class ConfigureJwtBearerOptionsTests
{
    private sealed class FakeTokenService : ITokenService
    {
        public int ExpirationSeconds => 900;

        public string GenerateAccessToken(UserDto user, Guid jti, DateTimeOffset now)
            => "fake-token";

        public Task<TunisiaEInvoicing.Modules.Identity.Contracts.TokenValidationResult> ValidateTokenAsync(
            string token,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new TunisiaEInvoicing.Modules.Identity.Contracts.TokenValidationResult(false, null, null, null, null, "fake"));

        public Task<ClaimsPrincipal> ValidateTokenToPrincipalAsync(
            string token,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ClaimsPrincipal(new ClaimsIdentity()));
    }

    [Fact]
    public void Constructor_NullTokenService_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new ConfigureJwtBearerOptions(null!));
    }

    [Fact]
    public void Configure_WhenTokenServiceIsNotInternalTokenService_ThrowsInvalidOperationException()
    {
        var configurator = new ConfigureJwtBearerOptions(new FakeTokenService());
        var options = new JwtBearerOptions();

        var ex = Assert.Throws<InvalidOperationException>(() =>
            configurator.Configure(JwtBearerDefaults.AuthenticationScheme, options));

        Assert.Contains("must be the internal TokenService", ex.Message);
    }

    [Fact]
    public void Configure_WhenTokenServiceIsInternalTokenService_AppliesValidationParameters()
    {
        using var rsa = RSA.Create(2048);
        using var tokenService = new TokenService(rsa, "tunisia-einvoicing", "tunisia-einvoicing-api", 15);
        var configurator = new ConfigureJwtBearerOptions(tokenService);
        var options = new JwtBearerOptions();

        configurator.Configure(JwtBearerDefaults.AuthenticationScheme, options);

        Assert.False(options.MapInboundClaims);
        Assert.Equal("sub", options.TokenValidationParameters.NameClaimType);
        Assert.Equal("role", options.TokenValidationParameters.RoleClaimType);
        Assert.Equal([SecurityAlgorithms.RsaSha256], options.TokenValidationParameters.ValidAlgorithms);
        Assert.Equal("tunisia-einvoicing", options.TokenValidationParameters.ValidIssuer);
        Assert.Equal("tunisia-einvoicing-api", options.TokenValidationParameters.ValidAudience);
    }
}
