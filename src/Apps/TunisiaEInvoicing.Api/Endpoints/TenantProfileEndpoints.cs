namespace TunisiaEInvoicing.Api.Endpoints;

using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Errors;
using TunisiaEInvoicing.Api.OpenApi;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Api.Validation;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

public static class TenantProfileEndpoints
{
    private const string LoggerCategory = "TunisiaEInvoicing.Api.Endpoints.TenantProfileEndpoints";

    private static readonly Action<ILogger, int, string, Exception?> LogProfileRejected =
        LoggerMessage.Define<int, string>(
            LogLevel.Warning,
            new EventId(321, "TenantProfileUpsertRejected"),
            "Rejected tenant profile upsert with status {StatusCode} code {Code}");

    private static readonly Action<ILogger, Exception?> LogProfileUnhandled =
        LoggerMessage.Define(
            LogLevel.Error,
            new EventId(322, "TenantProfileUpsertUnhandled"),
            "Unhandled failure during PUT /api/v1/tenant/profile");

    public static IEndpointRouteBuilder MapTenantProfileEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/v1/tenant");

        // 1. GET /api/v1/tenant/profile
        group.MapGet("/profile", async (
            HttpContext httpContext,
            ITenantProfileService profileService,
            CancellationToken cancellationToken) =>
        {
            var profile = await profileService.GetCurrentAsync(cancellationToken);
            if (profile is null)
            {
                return InvoiceProblemDetailsMapper.ToHttpResult(
                    new MappedProblem(
                        StatusCodes.Status404NotFound,
                        "https://tools.ietf.org/html/rfc9110#section-15.5.5",
                        "Not Found",
                        "Tenant supplier profile has not been configured.",
                        "tenant.profile_not_found"),
                    httpContext.Request.Path);
            }

            httpContext.Response.Headers.ETag = InvoiceEtag.Format(profile.ConcurrencyToken);
            return Results.Ok(MapResponse(profile));
        })
        .RequireAuthorization("invoice:read")
        .WithName("GetTenantProfile")
        .WithSummary("Retrieves the authenticated tenant's legal supplier profile and strong ETag.")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(TenantProfileResponse),
            ResponseHeaders: ["ETag"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks invoice:read policy.", []),
                [404] = ("Tenant profile does not exist.", ["tenant.profile_not_found"])
            }));

        // 2. PUT /api/v1/tenant/profile
        group.MapPut("/profile", async (
            HttpContext httpContext,
            ITenantProfileService profileService,
            ILoggerFactory loggerFactory,
            CancellationToken cancellationToken) =>
        {
            uint? expectedVersion = null;
            var ifMatchStatus = InvoiceEtag.TryParseIfMatch(httpContext.Request, out var parsedVersion);
            if (ifMatchStatus == IfMatchStatus.InvalidOrWeak)
            {
                return InvoiceProblemDetailsMapper.ToHttpResult(
                    new MappedProblem(
                        StatusCodes.Status412PreconditionFailed,
                        "https://tools.ietf.org/html/rfc9110#section-15.5.13",
                        "Precondition Failed",
                        "The supplied If-Match ETag is invalid or does not match.",
                        "invoice.precondition_failed"),
                    httpContext.Request.Path);
            }

            if (ifMatchStatus == IfMatchStatus.Valid)
            {
                expectedVersion = parsedVersion;
            }

            var parse = await StrictJsonBodyParser.ParseRequiredAsync<UpsertTenantProfileHttpRequest>(
                httpContext.Request,
                cancellationToken);

            if (!parse.IsSuccess)
            {
                return InvoiceProblemDetailsMapper.ToHttpResult(
                    new MappedProblem(
                        parse.StatusCode,
                        parse.StatusCode == StatusCodes.Status413PayloadTooLarge
                            ? "https://tools.ietf.org/html/rfc9110#section-15.5.14"
                            : "https://tools.ietf.org/html/rfc9110#section-15.5.1",
                        parse.StatusCode == StatusCodes.Status413PayloadTooLarge ? "Payload Too Large" : "Bad Request",
                        parse.Detail!,
                        parse.ErrorCode!,
                        parse.Errors),
                    httpContext.Request.Path);
            }

            var req = parse.Value!;
            var validationErrors = InvoiceRequestValidator.ValidateUpsertTenantProfile(req);
            if (validationErrors.Count > 0)
            {
                return InvoiceProblemDetailsMapper.ValidationProblem(validationErrors, instance: httpContext.Request.Path);
            }

            var command = new UpsertTenantProfileCommand(
                req.LegalName!.Trim(),
                req.MatriculeFiscal!.Trim(),
                req.Address!.Trim(),
                expectedVersion);

            try
            {
                var result = await profileService.UpsertCurrentAsync(command, cancellationToken);
                httpContext.Response.Headers.ETag = InvoiceEtag.Format(result.Profile.ConcurrencyToken);

                var responseBody = MapResponse(result.Profile);
                if (result.Created)
                {
                    return Results.Created("/api/v1/tenant/profile", responseBody);
                }

                return Results.Ok(responseBody);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var logger = loggerFactory.CreateLogger(LoggerCategory);
                var mapped = InvoiceProblemDetailsMapper.FromException(ex);
                if (mapped.StatusCode >= 500)
                {
                    LogProfileUnhandled(logger, ex);
                }
                else
                {
                    LogProfileRejected(logger, mapped.StatusCode, mapped.Code, null);
                }

                return InvoiceProblemDetailsMapper.ToHttpResult(mapped, httpContext.Request.Path);
            }
        })
        .RequireAuthorization("user:manage")
        .WithMetadata(new RequestSizeLimitAttribute(StrictJsonBodyParser.MaxInvoiceRequestBodyBytes))
        .WithName("UpsertTenantProfile")
        .WithSummary("Creates or updates the authenticated tenant's legal supplier profile (If-Match required when profile exists; matricule_fiscal locks after first issued document).")
        .WithMetadata(new ApiEndpointOpenApiMetadata(
            RequestBodyType: typeof(UpsertTenantProfileHttpRequest),
            SuccessStatusCode: 200,
            SuccessResponseType: typeof(TenantProfileResponse),
            AdditionalSuccessStatusCodes: [200, 201],
            RequestHeaders: ["If-Match"],
            RequireIfMatch: false,
            ResponseHeaders: ["ETag", "Location"],
            ProblemResponses: new Dictionary<int, (string, string[])>
            {
                [400] = ("Malformed JSON, unknown properties, or validation errors.", ["request.malformed_json", "request.unknown_property", "request.validation_failed"]),
                [401] = ("Missing or invalid Bearer token.", []),
                [403] = ("Authenticated role lacks user:manage policy.", []),
                [409] = ("Matricule fiscal is locked after issuance, or concurrent profile creation conflicted.", ["tenant.matricule_locked", "tenant.profile_conflict"]),
                [412] = ("Invalid or stale If-Match ETag.", ["invoice.precondition_failed"]),
                [413] = ("Payload exceeds 64 KiB.", ["request.payload_too_large"]),
                [422] = ("Invalid Matricule Fiscal format.", ["invoice.invalid_matricule_fiscal"]),
                [428] = ("Missing If-Match header when replacing an existing profile.", ["invoice.precondition_required"])
            }));

        return endpoints;
    }

    private static TenantProfileResponse MapResponse(TenantProfileContractDto dto)
    {
        return new TenantProfileResponse(
            dto.TenantId,
            dto.LegalName,
            dto.MatriculeFiscal,
            dto.Address,
            dto.CreatedAt,
            dto.UpdatedAt);
    }
}
