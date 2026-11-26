namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Modules.Identity.Contracts;

internal sealed class ConfigureJwtBearerOptions : IConfigureNamedOptions<JwtBearerOptions>
{
    private readonly ITokenService _tokenService;

    public ConfigureJwtBearerOptions(ITokenService tokenService)
    {
        ArgumentNullException.ThrowIfNull(tokenService);
        _tokenService = tokenService;
    }

    public void Configure(string? name, JwtBearerOptions options)
    {
        if (name == JwtBearerDefaults.AuthenticationScheme || string.IsNullOrEmpty(name))
        {
            Configure(options);
        }
    }

    public void Configure(JwtBearerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (_tokenService is not TokenService concreteService)
        {
            throw new InvalidOperationException(
                $"Configured {nameof(ITokenService)} implementation '{_tokenService.GetType().FullName}' must be the internal {nameof(TokenService)} so JWT bearer validation parameters stay consistent.");
        }

        options.TokenValidationParameters = concreteService.CreateValidationParameters();

        options.MapInboundClaims = false;

        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = context =>
            {
                var tenantClaim = context.Principal?.FindFirst("tenant_id")?.Value;
                var subClaim = context.Principal?.FindFirst("sub")?.Value;
                if (string.IsNullOrWhiteSpace(tenantClaim) || !Guid.TryParse(tenantClaim, out var tenantGuid) || tenantGuid == Guid.Empty ||
                    string.IsNullOrWhiteSpace(subClaim) || !Guid.TryParse(subClaim, out var subGuid) || subGuid == Guid.Empty)
                {
                    context.Fail("Token is missing valid subject or tenant_id claims.");
                }

                return Task.CompletedTask;
            },
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/problem+json";

                // RFC 6750 Bearer challenge without exposing raw IDX exception descriptions or internal claim expectations
                var wwwAuth = string.IsNullOrEmpty(context.Error)
                    ? "Bearer"
                    : "Bearer error=\"invalid_token\"";
                context.Response.Headers.Append("WWW-Authenticate", wwwAuth);

                var problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc9110#section-15.5.2",
                    Status = StatusCodes.Status401Unauthorized,
                    Title = "Unauthorized",
                    Detail = "Authentication credentials are required and were either missing, invalid, or expired.",
                    Instance = context.Request.Path
                };

                await context.Response.WriteAsync(
                    JsonSerializer.Serialize(problem),
                    context.HttpContext.RequestAborted);
            },
            OnForbidden = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/problem+json";

                var problem = new ProblemDetails
                {
                    Type = "https://tools.ietf.org/html/rfc9110#section-15.5.4",
                    Status = StatusCodes.Status403Forbidden,
                    Title = "Forbidden",
                    Detail = "You do not have permission to access this resource.",
                    Instance = context.Request.Path
                };

                await context.Response.WriteAsync(
                    JsonSerializer.Serialize(problem),
                    context.HttpContext.RequestAborted);
            }
        };
    }
}
