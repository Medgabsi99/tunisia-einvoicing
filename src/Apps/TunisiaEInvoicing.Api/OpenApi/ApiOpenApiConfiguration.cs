namespace TunisiaEInvoicing.Api.OpenApi;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Security;

internal sealed record ApiEndpointOpenApiMetadata(
    Type? RequestBodyType = null,
    bool RequestBodyOptional = false,
    int SuccessStatusCode = 200,
    Type? SuccessResponseType = null,
    string SuccessContentType = "application/json",
    bool SuccessIsBinaryOrTextPayload = false,
    string? SuccessSchemaFormat = null,
    string? SuccessPayloadDescription = null,
    int[]? AdditionalSuccessStatusCodes = null,
    string[]? RequestHeaders = null,
    bool RequireIfMatch = false,
    string[]? ResponseHeaders = null,
    IReadOnlyDictionary<int, (string Description, string[] Codes)>? ProblemResponses = null);

internal static class ApiOpenApiConfiguration
{
    public const string BearerSchemeId = "Bearer";

    public static void Configure(OpenApiOptions options)
    {
        options.AddDocumentTransformer(TransformDocumentAsync);
        options.AddOperationTransformer(TransformOperationAsync);
    }

    private static async Task TransformDocumentAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken)
    {
        document.Info = new OpenApiInfo
        {
            Title = "Tunisia E-Invoicing API",
            Version = "v1",
            Description = "Modular monolith HTTP API for Tunisian electronic invoicing (El Fatoora / TTN placeholder scope: draft lifecycle, atomic gapless issuance, tenant supplier profile, credit notes, idempotency, and append-only audit logs)."
        };

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();

        document.Components.SecuritySchemes[BearerSchemeId] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Asymmetric RS256 JWT access token issued by POST /api/v1/auth/login. Obtain a token at runtime; never pass tokens in query strings."
        };

        // Ensure all documented DTO and ProblemDetails schemas exist under components.schemas
        Type[] schemaTypes =
        [
            typeof(ProblemDetails),
            typeof(CreateDraftInvoiceHttpRequest),
            typeof(ReplaceDraftInvoiceHttpRequest),
            typeof(CreateCreditNoteDraftHttpRequest),
            typeof(UpsertTenantProfileHttpRequest),
            typeof(InvoiceDetailResponse),
            typeof(InvoiceSummaryResponse),
            typeof(SignInvoiceResponse),
            typeof(SubmitInvoiceResponse),
            typeof(ResubmitSubmissionResponse),
            typeof(SubmissionStatusResponse),
            typeof(RegistrationReceiptResponse),
            typeof(PagedResponse<InvoiceSummaryResponse>),
            typeof(PagedResponse<AuditLogItemResponse>),
            typeof(AuditChainVerificationResponse),
            typeof(TenantProfileResponse),
            typeof(LoginRequest),
            typeof(LoginResponse)
        ];

        foreach (var type in schemaTypes)
        {
            var schemaName = GetFriendlySchemaName(type);
            if (!document.Components.Schemas.ContainsKey(schemaName))
            {
                document.Components.Schemas[schemaName] = await context.GetOrCreateSchemaAsync(type, null, cancellationToken);
            }
        }
    }

    private static async Task TransformOperationAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var metadataList = context.Description.ActionDescriptor.EndpointMetadata;
        var isAnonymous = metadataList.OfType<IAllowAnonymous>().Any();

        if (!isAnonymous)
        {
            operation.Security ??= [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(BearerSchemeId, context.Document)] = []
            });
        }

        var spec = metadataList.OfType<ApiEndpointOpenApiMetadata>().FirstOrDefault();
        if (spec is null)
        {
            return;
        }

        if (spec.RequestBodyType is not null)
        {
            var reqSchema = await context.GetOrCreateSchemaAsync(spec.RequestBodyType, null, cancellationToken);
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = !spec.RequestBodyOptional,
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new OpenApiMediaType
                    {
                        Schema = reqSchema
                    }
                }
            };
        }

        if (spec.RequestHeaders is { Length: > 0 })
        {
            operation.Parameters ??= [];
            foreach (var headerName in spec.RequestHeaders)
            {
                if (operation.Parameters.Any(p => string.Equals(p.Name, headerName, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                operation.Parameters.Add(CreateHeaderParameter(headerName, spec.RequireIfMatch));
            }
        }

        operation.Responses ??= new OpenApiResponses();

        var successStatuses = new List<int> { spec.SuccessStatusCode };
        if (spec.AdditionalSuccessStatusCodes is { Length: > 0 })
        {
            foreach (var code in spec.AdditionalSuccessStatusCodes)
            {
                if (!successStatuses.Contains(code))
                {
                    successStatuses.Add(code);
                }
            }
        }

        IOpenApiSchema? successSchema = spec.SuccessResponseType is not null
            ? await context.GetOrCreateSchemaAsync(spec.SuccessResponseType, null, cancellationToken)
            : null;

        foreach (var status in successStatuses)
        {
            var response = new OpenApiResponse
            {
                Description = status switch
                {
                    201 => "Created",
                    202 => "Accepted",
                    _ => "OK"
                }
            };

            if (successSchema is not null)
            {
                response.Content = new Dictionary<string, OpenApiMediaType>
                {
                    [spec.SuccessContentType] = new OpenApiMediaType
                    {
                        Schema = successSchema
                    }
                };
            }
            else if (spec.SuccessIsBinaryOrTextPayload)
            {
                response.Content = new Dictionary<string, OpenApiMediaType>
                {
                    [spec.SuccessContentType] = new OpenApiMediaType
                    {
                        Schema = new OpenApiSchema
                        {
                            Type = JsonSchemaType.String,
                            Format = spec.SuccessSchemaFormat,
                            Description = spec.SuccessPayloadDescription
                                ?? "Stored UTF-8 placeholder XML bytes with an interim enveloped XMLDSig signature (NOT TEIF-compliant, NOT XAdES, NOT qualified, and NOT TTN-accepted)."
                        }
                    }
                };
            }

            if (spec.ResponseHeaders is { Length: > 0 })
            {
                response.Headers = new Dictionary<string, IOpenApiHeader>();
                foreach (var headerName in spec.ResponseHeaders)
                {
                    if (string.Equals(headerName, IdempotencyRequestHasher.ReplayedHeaderName, StringComparison.OrdinalIgnoreCase) &&
                        status != 201)
                    {
                        continue;
                    }

                    if (string.Equals(headerName, "Location", StringComparison.OrdinalIgnoreCase) &&
                        status != 201 &&
                        status != 202)
                    {
                        continue;
                    }

                    response.Headers[headerName] = CreateResponseHeader(headerName);
                }
            }

            operation.Responses[status.ToString(CultureInfo.InvariantCulture)] = response;
        }

        if (spec.ProblemResponses is not null)
        {
            var problemSchema = await context.GetOrCreateSchemaAsync(typeof(ProblemDetails), null, cancellationToken);
            foreach (var (status, info) in spec.ProblemResponses.OrderBy(k => k.Key))
            {
                var codesText = info.Codes.Length > 0
                    ? $" Stable \"code\" values: {string.Join(", ", info.Codes)}."
                    : string.Empty;

                var response = new OpenApiResponse
                {
                    Description = info.Description + codesText,
                    Content = new Dictionary<string, OpenApiMediaType>
                    {
                        ["application/problem+json"] = new OpenApiMediaType
                        {
                            Schema = problemSchema
                        }
                    }
                };

                if ((status == 409 && info.Codes.Contains("idempotency.in_progress", StringComparer.Ordinal)) ||
                    status == 429)
                {
                    response.Headers = new Dictionary<string, IOpenApiHeader>
                    {
                        ["Retry-After"] = CreateResponseHeader("Retry-After")
                    };
                }

                operation.Responses[status.ToString(CultureInfo.InvariantCulture)] = response;
            }
        }
    }

    private static OpenApiParameter CreateHeaderParameter(string headerName, bool requireIfMatch)
    {
        return headerName switch
        {
            "If-Match" => new OpenApiParameter
            {
                Name = "If-Match",
                In = ParameterLocation.Header,
                Required = requireIfMatch,
                Description = requireIfMatch
                    ? "Strong quoted opaque ETag obtained from the latest GET/POST/PUT response (428 if missing, 412 if weak/wildcard/stale)."
                    : "Strong quoted opaque ETag required when replacing an existing resource (428 if missing when resource exists; 412 if weak/wildcard/stale).",
                Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Description = "Strong quoted ETag token, e.g. \"AAAAAA\""
                }
            },
            IdempotencyRequestHasher.HeaderName => new OpenApiParameter
            {
                Name = IdempotencyRequestHasher.HeaderName,
                In = ParameterLocation.Header,
                Required = false,
                Description = "Optional idempotency key (16-64 characters matching ^[A-Za-z0-9_-]{16,64}$). Retained for 24 hours per tenant; replay returns current state with Idempotent-Replayed: true.",
                Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    MinLength = 16,
                    MaxLength = 64,
                    Pattern = "^[A-Za-z0-9_-]{16,64}$"
                }
            },
            _ => new OpenApiParameter
            {
                Name = headerName,
                In = ParameterLocation.Header,
                Required = false,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            }
        };
    }

    private static OpenApiHeader CreateResponseHeader(string headerName)
    {
        return headerName switch
        {
            "ETag" => new OpenApiHeader
            {
                Description = "Strong quoted opaque Base64 concurrency token derived from PostgreSQL xmin.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "Location" => new OpenApiHeader
            {
                Description = "Relative URI of the created resource.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uri-reference" }
            },
            IdempotencyRequestHasher.ReplayedHeaderName => new OpenApiHeader
            {
                Description = "Emitted with value 'true' when the response replays an existing non-expired idempotency record (reflects current resource state).",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "Retry-After" => new OpenApiHeader
            {
                Description = "Seconds to wait before retrying when an in-flight request holds the same Idempotency-Key lock (emits '1').",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "Content-Disposition" => new OpenApiHeader
            {
                Description = "Attachment filename derived solely from the allocated invoice number ('attachment; filename=\"<invoiceNumber>.xml\"' or '.pdf').",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "Cache-Control" => new OpenApiHeader
            {
                Description = "Cache control directive ('no-store') prohibiting caching of signed XML documents, submission statuses, or MOCK receipts.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "X-Content-Type-Options" => new OpenApiHeader
            {
                Description = "Fixed 'nosniff' header preventing browser MIME type sniffing.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "X-Document-Profile" => new OpenApiHeader
            {
                Description = "Profile label ('placeholder-v0; interim-xmldsig') explicitly denoting placeholder XML that is NOT TEIF-compliant, NOT XAdES, NOT qualified, and NOT TTN-accepted.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "X-Mock-Ttn-Profile" => new OpenApiHeader
            {
                Description = "Mock gateway profile label ('mock-v0') explicitly denoting a local MOCK TTN simulation protocol, NOT real El Fatoora/TTN.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            "X-Mock-Ttn-Notice" => new OpenApiHeader
            {
                Description = "Honesty notice ('MOCK receipt, not a TTN countersignature') clarifying that the payload is a MOCK test receipt and NOT a TTN countersignature.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            },
            _ => new OpenApiHeader
            {
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            }
        };
    }

    private static string GetFriendlySchemaName(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var genericName = type.Name.Split('`')[0];
        var args = string.Join("Of", type.GetGenericArguments().Select(GetFriendlySchemaName));
        return $"{genericName}Of{args}";
    }
}
