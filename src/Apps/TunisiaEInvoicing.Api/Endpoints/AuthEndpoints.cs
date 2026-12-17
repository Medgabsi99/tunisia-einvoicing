namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth");

        group.MapPost("/login", async (
            HttpContext httpContext,
            LoginRequest request,
            IAuthenticationService authService,
            ITokenService tokenService,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.Pragma = "no-cache";

            var command = new LoginCommand(request.Email, request.Password);
            var result = await authService.LoginAsync(command, cancellationToken);

            if (!result.IsSuccess)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized,
                    title: "Unauthorized",
                    detail: result.Error ?? "Invalid email or password.",
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.2");
            }

            return Results.Ok(new LoginResponse(
                result.AccessToken!,
                "Bearer",
                result.ExpiresIn ?? tokenService.ExpirationSeconds,
                result.User!));
        })
        .AllowAnonymous()
        .RequireRateLimiting(TunisiaEInvoicing.Api.Security.ApiRateLimitingPolicyNames.Login)
        .WithName("Login")
        .WithSummary("Authenticates a user and returns an asymmetric JWT access token.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(LoginRequest),
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(LoginResponse),
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [401] = ("Invalid credentials or locked account.", []),
                [429] = ("Per-IP login or global API rate limit exceeded.", [TunisiaEInvoicing.Api.Security.ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode])
            }));

        group.MapGet("/me", (ClaimsPrincipal user, ITenantContext tenantContext) =>
        {
            var userId = user.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? user.FindFirst("sub")?.Value;
            var email = user.FindFirst(ClaimTypes.Email)?.Value
                ?? user.FindFirst("email")?.Value;
            var role = user.FindFirst(ClaimTypes.Role)?.Value
                ?? user.FindFirst("role")?.Value;

            return Results.Ok(new
            {
                userId,
                tenantId = tenantContext.CurrentTenantId.Value.ToString(),
                email,
                role
            });
        })
        .RequireAuthorization("auth:me")
        .WithName("GetCurrentUser")
        .WithSummary("Returns claims for the authenticated user and resolved tenant.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [401] = ("Missing or invalid Bearer token.", [])
            }));

        return endpoints;
    }
}

public sealed record LoginRequest(string Email, string Password);

public sealed record LoginResponse(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    UserDto User);
