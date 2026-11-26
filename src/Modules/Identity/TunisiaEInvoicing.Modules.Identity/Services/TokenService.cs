namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TunisiaEInvoicing.Modules.Identity.Contracts;

internal sealed class TokenService : ITokenService, IDisposable
{
    private static readonly Action<ILogger, string, Exception?> LogEphemeralKeyWarning =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(1, "EphemeralJwtKey"), "{Environment} environment detected with no configured JWT key. Using an ephemeral in-memory RSA key. Tokens will be invalidated upon restart.");

    private readonly RSA _rsaKey;
    private readonly bool _ownsKey;
    private readonly string _issuer;
    private readonly string _audience;
    private readonly int _expirationMinutes;
    private readonly JsonWebTokenHandler _tokenHandler = new();
    private readonly RsaSecurityKey _signingKey;
    private readonly RsaSecurityKey _validationKey;

    public int ExpirationSeconds => _expirationMinutes * 60;

    public TokenService(
        IConfiguration configuration,
        IHostEnvironment environment,
        ILogger<TokenService> logger)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(logger);

        _issuer = configuration["Identity:Jwt:Issuer"] ?? "tunisia-einvoicing";
        _audience = configuration["Identity:Jwt:Audience"] ?? "tunisia-einvoicing-api";

        var expString = configuration["Identity:Jwt:ExpirationMinutes"];
        var expirationMinutes = 15;
        if (!string.IsNullOrWhiteSpace(expString))
        {
            if (!int.TryParse(expString, out expirationMinutes))
            {
                throw new InvalidOperationException(
                    $"Invalid configuration value for 'Identity:Jwt:ExpirationMinutes': '{expString}'. Must be an integer between 1 and 60.");
            }
        }

        if (expirationMinutes < 1 || expirationMinutes > 60)
        {
            throw new InvalidOperationException(
                $"Configuration value for 'Identity:Jwt:ExpirationMinutes' must be between 1 and 60, but was {expirationMinutes}.");
        }
        _expirationMinutes = expirationMinutes;

        var privateKeyPem = configuration["Identity:Jwt:PrivateKeyPem"]
            ?? Environment.GetEnvironmentVariable("JWT_PRIVATE_KEY_PEM");

        if (!string.IsNullOrWhiteSpace(privateKeyPem))
        {
            _rsaKey = RSA.Create();
            _rsaKey.ImportFromPem(privateKeyPem);
            _ownsKey = true;

            if (_rsaKey.KeySize < 2048)
            {
                throw new InvalidOperationException(
                    $"RSA key size must be at least 2048 bits, but was {_rsaKey.KeySize} bits.");
            }
        }
        else
        {
            var isDev = environment.IsDevelopment();
            var isTesting = environment.IsEnvironment("Testing");

            if (isDev || isTesting)
            {
                _rsaKey = RSA.Create(2048);
                _ownsKey = true;

                LogEphemeralKeyWarning(logger, environment.EnvironmentName, null);
            }
            else
            {
                throw new InvalidOperationException(
                    "JWT signing key material is missing. In production and staging environments, 'Identity:Jwt:PrivateKeyPem' or 'JWT_PRIVATE_KEY_PEM' must be configured.");
            }
        }

        _signingKey = new RsaSecurityKey(_rsaKey) { KeyId = "tunisia-einvoicing-key-1" };
        _validationKey = new RsaSecurityKey(_rsaKey.ExportParameters(false)) { KeyId = "tunisia-einvoicing-key-1" };
    }

    // Constructor for testing with specific RSA key
    internal TokenService(RSA rsaKey, string issuer = "tunisia-einvoicing", string audience = "tunisia-einvoicing-api", int expirationMinutes = 15)
    {
        ArgumentNullException.ThrowIfNull(rsaKey);
        if (rsaKey.KeySize < 2048)
        {
            throw new ArgumentException($"RSA key size must be at least 2048 bits, but was {rsaKey.KeySize} bits.", nameof(rsaKey));
        }

        if (expirationMinutes < 1 || expirationMinutes > 60)
        {
            throw new ArgumentOutOfRangeException(nameof(expirationMinutes), expirationMinutes, "Expiration minutes must be between 1 and 60.");
        }

        _rsaKey = rsaKey;
        _ownsKey = false;
        _issuer = issuer;
        _audience = audience;
        _expirationMinutes = expirationMinutes;
        _signingKey = new RsaSecurityKey(_rsaKey) { KeyId = "tunisia-einvoicing-key-1" };
        _validationKey = new RsaSecurityKey(_rsaKey.ExportParameters(false)) { KeyId = "tunisia-einvoicing-key-1" };
    }

    public string GenerateAccessToken(UserDto user, Guid jti, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(user);

        var credentials = new SigningCredentials(_signingKey, SecurityAlgorithms.RsaSha256);

        var claims = new Dictionary<string, object>
        {
            [JwtRegisteredClaimNames.Sub] = user.Id.ToString(),
            ["tenant_id"] = user.TenantId.ToString(),
            [JwtRegisteredClaimNames.Email] = user.Email,
            ["role"] = user.Role.ToString(),
            [JwtRegisteredClaimNames.Jti] = jti.ToString()
        };

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = _issuer,
            Audience = _audience,
            Claims = claims,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddMinutes(_expirationMinutes).UtcDateTime,
            SigningCredentials = credentials
        };

        return _tokenHandler.CreateToken(descriptor);
    }

    public async Task<Contracts.TokenValidationResult> ValidateTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return new Contracts.TokenValidationResult(false, null, null, null, null, "Token is empty or null.");
        }

        var validationParameters = CreateValidationParameters();

        var result = await _tokenHandler.ValidateTokenAsync(token, validationParameters);
        if (!result.IsValid)
        {
            return new Contracts.TokenValidationResult(
                false,
                null,
                null,
                null,
                null,
                result.Exception?.Message ?? "Token validation failed.");
        }

        var claims = result.Claims;

        claims.TryGetValue(JwtRegisteredClaimNames.Sub, out var subObj);
        claims.TryGetValue("tenant_id", out var tenantObj);
        claims.TryGetValue(JwtRegisteredClaimNames.Email, out var emailObj);
        claims.TryGetValue("role", out var roleObj);

        var userId = Guid.TryParse(subObj?.ToString(), out var parsedUser) ? (Guid?)parsedUser : null;
        var tenantId = Guid.TryParse(tenantObj?.ToString(), out var parsedTenant) ? (Guid?)parsedTenant : null;

        return new Contracts.TokenValidationResult(
            true,
            userId,
            tenantId,
            emailObj?.ToString(),
            roleObj?.ToString(),
            null);
    }

    public async Task<ClaimsPrincipal> ValidateTokenToPrincipalAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new SecurityTokenException("Token cannot be null or empty.");
        }

        var parameters = CreateValidationParameters();
        var result = await _tokenHandler.ValidateTokenAsync(token, parameters);

        if (!result.IsValid)
        {
            throw result.Exception ?? new SecurityTokenException("Invalid token.");
        }

        return new ClaimsPrincipal(result.ClaimsIdentity);
    }

    internal TokenValidationParameters CreateValidationParameters()
    {
        return new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = _issuer,
            ValidateAudience = true,
            ValidAudience = _audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(5),
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = _validationKey,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256], // Pinned: strictly rejects "none" and algorithm substitution
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            NameClaimType = "sub",
            RoleClaimType = "role"
        };
    }

    public void Dispose()
    {
        if (_ownsKey)
        {
            _rsaKey.Dispose();
        }
    }
}
