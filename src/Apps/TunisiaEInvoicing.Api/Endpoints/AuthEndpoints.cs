namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TunisiaEInvoicing.Modules.Identity.Contracts;

public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth");

        group.MapPost("/login", async (
            LoginRequest request,
            IAuthenticationService authService,
            ITokenService tokenService,
            CancellationToken cancellationToken) =>
        {
            var command = new LoginCommand(request.Email, request.Password);
            var result = await authService.LoginAsync(command, cancellationToken);

            if (!result.IsSuccess)
            {
                return Results.Json(
                    new { error = result.Error ?? "Invalid email or password." },
                    statusCode: StatusCodes.Status401Unauthorized);
            }

            return Results.Ok(new LoginResponse(
                result.AccessToken!,
                "Bearer",
                result.ExpiresIn ?? tokenService.ExpirationSeconds,
                result.User!));
        })
        .AllowAnonymous()
        .WithName("Login")
        .WithSummary("Authenticates a user and returns an asymmetric JWT access token.");

        return endpoints;
    }
}

public sealed record LoginRequest(string Email, string Password);

public sealed record LoginResponse(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    UserDto User);
