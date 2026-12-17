namespace TunisiaEInvoicing.Api.Endpoints;

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Errors;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Api.Validation;
using TunisiaEInvoicing.Modules.Audit.Contracts;

public static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/audit");

        group.MapGet("/", async (
            HttpContext httpContext,
            IAuditLogQueryService auditQueryService,
            CancellationToken cancellationToken) =>
        {
            if (!InvoiceRequestValidator.TryParseAuditListQuery(httpContext.Request.Query, out var auditQuery, out var errors))
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(errors, instance: httpContext.Request.Path);
            }

            var page = await auditQueryService.QueryAsync(auditQuery!, cancellationToken);
            var items = page.Items.Select(a => new AuditLogItemResponse(
                a.Id,
                a.EntityType,
                a.EntityId,
                a.Action,
                a.Details,
                a.Timestamp)).ToList();

            return Results.Ok(new PagedResponse<AuditLogItemResponse>(
                items,
                page.Page,
                page.PageSize,
                page.Total));
        })
        .RequireAuthorization("audit:read")
        .WithName("ListAuditEntries")
        .WithSummary("Reads tenant-scoped append-only audit log entries with filtering and paging.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(PagedResponse<AuditLogItemResponse>),
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Invalid paging or filter query parameters.", ["request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks audit:read policy.", [])
            }));

        group.MapGet("/verify", async (
            HttpContext httpContext,
            IAuditChainVerificationService chainVerifier,
            CancellationToken cancellationToken) =>
        {
            httpContext.Response.Headers.CacheControl = "no-store";
            var result = await chainVerifier.VerifyCurrentTenantAsync(cancellationToken);

            return Results.Ok(new AuditChainVerificationResponse(
                result.TenantId,
                result.IsValid,
                result.EntryCount,
                result.FirstSequenceNumber,
                result.LastSequenceNumber,
                result.HeadHash,
                result.BrokenSequenceNumber,
                result.FailureReason));
        })
        .RequireAuthorization("audit:read")
        .RequireRateLimiting(TunisiaEInvoicing.Api.Security.ApiRateLimitingPolicyNames.Expensive)
        .WithName("VerifyAuditChain")
        .WithSummary("Verifies the authenticated tenant's per-tenant SHA-256 audit log hash chain.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(AuditChainVerificationResponse),
            ResponseHeaders: ["Cache-Control"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks audit:read policy.", []),
                [429] = ("Rate limit exceeded for expensive audit chain verification.", [TunisiaEInvoicing.Api.Security.ApiRateLimitingServiceCollectionExtensions.ExceededErrorCode]),
                [500] = ("Unexpected failure while verifying audit hash chain.", ["server.internal_error"])
            }));

        return endpoints;
    }
}
