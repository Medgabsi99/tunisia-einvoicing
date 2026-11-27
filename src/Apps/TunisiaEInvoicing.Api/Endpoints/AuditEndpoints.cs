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

        return endpoints;
    }
}
