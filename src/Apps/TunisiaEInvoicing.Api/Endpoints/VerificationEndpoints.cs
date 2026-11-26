namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;

public static class VerificationEndpoints
{
    public static IEndpointRouteBuilder MapVerificationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/verification");

        // Permission-specific verification probes per ADR 0005 matrix (no real invoice endpoints in Phase 4)
        group.MapPost("/permissions/invoice-create", () => Results.Ok(new { permission = "invoice:create", status = "granted" }))
            .RequireAuthorization("invoice:create")
            .WithName("VerifyInvoiceCreate");

        group.MapPost("/permissions/invoice-issue", () => Results.Ok(new { permission = "invoice:issue", status = "granted" }))
            .RequireAuthorization("invoice:issue")
            .WithName("VerifyInvoiceIssue");

        group.MapGet("/permissions/invoice-read", () => Results.Ok(new { permission = "invoice:read", status = "granted" }))
            .RequireAuthorization("invoice:read")
            .WithName("VerifyInvoiceRead");

        group.MapGet("/permissions/audit-read", () => Results.Ok(new { permission = "audit:read", status = "granted" }))
            .RequireAuthorization("audit:read")
            .WithName("VerifyAuditRead");

        group.MapGet("/permissions/user-manage", () => Results.Ok(new { permission = "user:manage", status = "granted" }))
            .RequireAuthorization("user:manage")
            .WithName("VerifyUserManage");

        // Fallback policy test endpoint: has NO explicit .RequireAuthorization() call.
        // Proves ASP.NET Core FallbackPolicy (default-deny) protects endpoints lacking explicit policy attributes.
        group.MapGet("/no-policy", () => Results.Ok(new { message = "default-deny fallback satisfied" }))
            .WithName("VerifyDefaultDenyFallback");

        // Cross-tenant claim resolution echo endpoints:
        // Proves tenant context resolves strictly from token claim 'tenant_id', ignoring conflicting header/query/body.
        group.MapGet("/tenant-echo", (
            ITenantContext tenantContext,
            [FromHeader(Name = "X-Tenant-Id")] string? headerTenant,
            [FromQuery(Name = "tenant_id")] string? queryTenant) =>
        {
            return Results.Ok(new
            {
                resolvedTenantId = tenantContext.CurrentTenantId.Value,
                ignoredHeaderTenant = headerTenant,
                ignoredQueryTenant = queryTenant
            });
        })
        .WithName("VerifyTenantEchoGet");

        group.MapPost("/tenant-echo", (
            ITenantContext tenantContext,
            [FromHeader(Name = "X-Tenant-Id")] string? headerTenant,
            [FromQuery(Name = "tenant_id")] string? queryTenant,
            [FromBody] ConflictingTenantBody? body) =>
        {
            return Results.Ok(new
            {
                resolvedTenantId = tenantContext.CurrentTenantId.Value,
                ignoredHeaderTenant = headerTenant,
                ignoredQueryTenant = queryTenant,
                ignoredBodyTenant = body?.TenantId
            });
        })
        .WithName("VerifyTenantEchoPost");

        // Database-backed cross-tenant verification endpoints (Identity module EF global query filter):
        // Proves a token for tenant A cannot read or modify tenant B's database records (returns 404 ProblemDetails),
        // even when conflicting tenant IDs are sent via header, query string, or body.
        group.MapGet("/users/{userId:guid}", async (
            Guid userId,
            ITenantUserVerificationService verificationService,
            CancellationToken cancellationToken) =>
        {
            var user = await verificationService.GetUserInCurrentTenantAsync(userId, cancellationToken);
            if (user is null)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Not Found",
                    detail: "User was not found in the current tenant.",
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");
            }

            return Results.Ok(user);
        })
        .RequireAuthorization("user:manage")
        .WithName("VerifyGetTenantUser");

        group.MapPost("/users/{userId:guid}/deactivate", async (
            Guid userId,
            ITenantUserVerificationService verificationService,
            [FromHeader(Name = "X-Tenant-Id")] string? headerTenant,
            [FromQuery(Name = "tenant_id")] string? queryTenant,
            [FromBody] ConflictingTenantBody? body,
            CancellationToken cancellationToken) =>
        {
            var deactivated = await verificationService.DeactivateUserInCurrentTenantAsync(userId, cancellationToken);
            if (!deactivated)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Not Found",
                    detail: "User was not found in the current tenant.",
                    type: "https://tools.ietf.org/html/rfc9110#section-15.5.5");
            }

            return Results.Ok(new
            {
                deactivatedUserId = userId,
                ignoredHeaderTenant = headerTenant,
                ignoredQueryTenant = queryTenant,
                ignoredBodyTenant = body?.TenantId
            });
        })
        .RequireAuthorization("user:manage")
        .WithName("VerifyDeactivateTenantUser");

        return endpoints;
    }
}

public sealed record ConflictingTenantBody(Guid? TenantId, string? Payload);
