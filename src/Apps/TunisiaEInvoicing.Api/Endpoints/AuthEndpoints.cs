namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;

public static class AuthEndpoints
{
    public const int MaxLoginRequestBodyBytes = 4_096; // 4 KiB [OPEN 42 / ADR 0016]

    private static readonly JsonSerializerOptions LoginJsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/auth");

        group.MapPost("/login", async (
            HttpContext httpContext,
            IAuthenticationService authService,
            ITokenService tokenService,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            httpContext.Response.Headers.Pragma = "no-cache";

            var (request, parseError) = await ReadLoginRequestAsync(httpContext, cancellationToken);
            if (parseError is not null)
            {
                return parseError;
            }

            var command = new LoginCommand(request!.Email, request.Password);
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
        .WithMetadata(new RequestSizeLimitAttribute(MaxLoginRequestBodyBytes))
        .RequireRateLimiting(ApiRateLimitingPolicyNames.Login)
        .WithName("Login")
        .WithSummary("Authenticates a user and returns an asymmetric JWT access token.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(LoginRequest),
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(LoginResponse),
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [401] = ("Invalid credentials or locked account.", []),
                [413] = ("Request body exceeds the 4 KiB limit.", ["request.payload_too_large"]),
                [429] = ("Per-IP login or global API rate limit exceeded.", [ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode])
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

    private static async Task<(LoginRequest? Request, IResult? Error)> ReadLoginRequestAsync(
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var request = httpContext.Request;
        var traceId = Activity.Current?.TraceId.ToString() ?? httpContext.TraceIdentifier;

        if (request.ContentLength.HasValue && request.ContentLength.Value > MaxLoginRequestBodyBytes)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload Too Large",
                detail: $"Request body exceeds the maximum allowed size of {MaxLoginRequestBodyBytes} bytes.",
                instance: request.Path,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "request.payload_too_large",
                    ["traceId"] = traceId
                }));
        }

        if (!request.HasJsonContentType())
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status415UnsupportedMediaType,
                title: "Unsupported Media Type",
                detail: "The request content type is not supported.",
                instance: request.Path,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.16",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "request.unsupported_media_type",
                    ["traceId"] = traceId
                }));
        }

        var (bytes, tooLarge) = await StrictJsonBodyParser.ReadBoundedBodyAsync(
            request,
            MaxLoginRequestBodyBytes,
            cancellationToken);
        if (tooLarge)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status413PayloadTooLarge,
                title: "Payload Too Large",
                detail: $"Request body exceeds the maximum allowed size of {MaxLoginRequestBodyBytes} bytes.",
                instance: request.Path,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.14",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "request.payload_too_large",
                    ["traceId"] = traceId
                }));
        }

        if (bytes.Length == 0)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Bad Request",
                detail: "The request payload is malformed or invalid.",
                instance: request.Path,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "request.malformed_request",
                    ["traceId"] = traceId
                }));
        }

        try
        {
            var loginRequest = JsonSerializer.Deserialize<LoginRequest>(bytes, LoginJsonOptions);
            if (loginRequest is null || loginRequest.Email is null || loginRequest.Password is null)
            {
                return (null, Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Bad Request",
                    detail: "The request payload is malformed or invalid.",
                    instance: request.Path,
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                    extensions: new Dictionary<string, object?>
                    {
                        ["code"] = "request.malformed_request",
                        ["traceId"] = traceId
                    }));
            }

            return (loginRequest, null);
        }
        catch (JsonException)
        {
            return (null, Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Bad Request",
                detail: "The request payload is malformed or invalid.",
                instance: request.Path,
                type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                extensions: new Dictionary<string, object?>
                {
                    ["code"] = "request.malformed_request",
                    ["traceId"] = traceId
                }));
        }
    }
}

public sealed record LoginRequest(string Email, string Password);

public sealed record LoginResponse(
    string AccessToken,
    string TokenType,
    int ExpiresIn,
    UserDto User);
