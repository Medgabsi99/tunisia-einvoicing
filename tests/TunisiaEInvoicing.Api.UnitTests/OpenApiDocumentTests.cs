namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class OpenApiDocumentTests
{
    private static readonly HashSet<string> AnonymousAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        "/",
        "/health",
        "/health/live",
        "/health/ready",
        "/api/v1/auth/login",
        "/openapi/{documentName}.json"
    };

    [Fact]
    public async Task DevelopmentHost_OpenApiDocument_IncludesBearerSchemeAllProtectedRoutesHeadersProblemDetailsAndNoSecrets()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Development");
        });

        var client = factory.CreateClient();
        var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var rawJson = await response.Content.ReadAsStringAsync();

        // Must never contain secrets or example JWT tokens
        Assert.DoesNotContain("-----BEGIN", rawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("eyJ", rawJson, StringComparison.Ordinal);
        Assert.DoesNotContain("PrivateKey", rawJson, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;

        // 1. Bearer security scheme
        var securitySchemes = root.GetProperty("components").GetProperty("securitySchemes");
        Assert.True(securitySchemes.TryGetProperty("Bearer", out var bearerScheme));
        Assert.Equal("http", bearerScheme.GetProperty("type").GetString());
        Assert.Equal("bearer", bearerScheme.GetProperty("scheme").GetString());
        Assert.Equal("JWT", bearerScheme.GetProperty("bearerFormat").GetString());

        // 2. DTO and ProblemDetails schemas present
        var schemas = root.GetProperty("components").GetProperty("schemas");
        foreach (var requiredSchema in new[]
        {
            "ProblemDetails",
            "CreateDraftInvoiceHttpRequest",
            "ReplaceDraftInvoiceHttpRequest",
            "CreateCreditNoteDraftHttpRequest",
            "UpsertTenantProfileHttpRequest",
            "InvoiceDetailResponse",
            "SignInvoiceResponse",
            "SubmitInvoiceResponse",
            "ResubmitSubmissionResponse",
            "SubmissionStatusResponse",
            "RegistrationReceiptResponse",
            "TenantProfileResponse",
            "LoginRequest",
            "LoginResponse"
        })
        {
            Assert.True(schemas.TryGetProperty(requiredSchema, out _), $"Expected schema '{requiredSchema}' in OpenAPI components.schemas.");
        }

        var loginUserRoleSchema = schemas
            .GetProperty("LoginResponse")
            .GetProperty("properties")
            .GetProperty("user")
            .GetProperty("properties")
            .GetProperty("role");
        Assert.True(loginUserRoleSchema.TryGetProperty("enum", out var roleEnumElement));
        var roleEnumValues = roleEnumElement.EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();
        Assert.Equal(["Admin", "Accountant", "Auditor"], roleEnumValues);

        // 3. Derive expected routes and security requirements dynamically from EndpointDataSource
        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        var pathsElement = root.GetProperty("paths");

        var expectedRouteEndpoints = endpointDataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e =>
            {
                var path = NormalizePath(e.RoutePattern.RawText);
                return path.StartsWith("/api/v1/invoices", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/v1/audit", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/v1/tenant", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/v1/auth", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/", StringComparison.Ordinal);
            })
            .ToList();

        Assert.NotEmpty(expectedRouteEndpoints);

        foreach (var endpoint in expectedRouteEndpoints)
        {
            var openApiPath = NormalizePath(endpoint.RoutePattern.RawText);
            Assert.True(pathsElement.TryGetProperty(openApiPath, out var pathItem), $"Missing path '{openApiPath}' in OpenAPI document.");

            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var httpMethod in methods)
            {
                var lowerMethod = httpMethod.ToLowerInvariant();
                Assert.True(pathItem.TryGetProperty(lowerMethod, out var operation), $"Missing operation '{httpMethod} {openApiPath}' in OpenAPI document.");

                var isAnonymous = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null || AnonymousAllowList.Contains(openApiPath);
                if (isAnonymous)
                {
                    Assert.False(operation.TryGetProperty("security", out _), $"Anonymous endpoint '{httpMethod} {openApiPath}' must not require Bearer security.");
                }
                else
                {
                    Assert.True(operation.TryGetProperty("security", out var secArray), $"Protected endpoint '{httpMethod} {openApiPath}' must require Bearer security.");
                    var hasBearer = secArray.EnumerateArray().Any(req => req.TryGetProperty("Bearer", out _));
                    Assert.True(hasBearer, $"Protected endpoint '{httpMethod} {openApiPath}' security array must reference Bearer.");
                }
            }
        }

        // 4. Verify operation summaries, headers (ETag, If-Match, Idempotency-Key), and ProblemDetails status codes
        var postLoginOp = pathsElement.GetProperty("/api/v1/auth/login").GetProperty("post");
        Assert.True(postLoginOp.GetProperty("responses").TryGetProperty("413", out var login413));
        Assert.True(login413.GetProperty("content").TryGetProperty("application/problem+json", out _));
        Assert.Contains("request.payload_too_large", login413.GetProperty("description").GetString()!, StringComparison.Ordinal);

        var postInvoicesOp = pathsElement.GetProperty("/api/v1/invoices").GetProperty("post");
        Assert.False(string.IsNullOrWhiteSpace(postInvoicesOp.GetProperty("summary").GetString()));
        Assert.Contains(postInvoicesOp.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.True(postInvoicesOp.GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty("ETag", out _));
        Assert.True(postInvoicesOp.GetProperty("responses").GetProperty("201").GetProperty("headers").TryGetProperty("Idempotent-Replayed", out _));
        Assert.True(postInvoicesOp.GetProperty("responses").TryGetProperty("422", out var post422));
        Assert.Contains("tenant.supplier_profile_missing", post422.GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("invoice.issue_date_in_future", post422.GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("idempotency.key_reuse_mismatch", post422.GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.True(postInvoicesOp.GetProperty("responses").TryGetProperty("409", out var post409));
        Assert.Contains("idempotency.in_progress", post409.GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.True(post409.GetProperty("headers").TryGetProperty("Retry-After", out _));

        var putInvoiceOp = pathsElement.GetProperty("/api/v1/invoices/{id}").GetProperty("put");
        Assert.Contains(putInvoiceOp.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "If-Match" && p.GetProperty("required").GetBoolean());
        foreach (var status in new[] { "400", "401", "403", "404", "409", "412", "413", "422", "428" })
        {
            Assert.True(putInvoiceOp.GetProperty("responses").TryGetProperty(status, out var respObj), $"Expected status '{status}' on PUT /api/v1/invoices/{{id}}.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }

        var putProfileOp = pathsElement.GetProperty("/api/v1/tenant/profile").GetProperty("put");
        Assert.Contains(putProfileOp.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "If-Match");
        Assert.True(putProfileOp.GetProperty("responses").TryGetProperty("409", out var profile409));
        Assert.Contains("tenant.matricule_locked", profile409.GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("tenant.profile_conflict", profile409.GetProperty("description").GetString()!, StringComparison.Ordinal);

        // 5. Phase 6 Part B: POST /api/v1/invoices/{id}/sign and GET /api/v1/invoices/{id}/signed-document
        Assert.True(schemas.GetProperty("InvoiceDetailResponse").GetProperty("properties").TryGetProperty("signedAt", out _));
        Assert.True(schemas.GetProperty("InvoiceSummaryResponse").GetProperty("properties").TryGetProperty("signedAt", out _));
        Assert.True(schemas.GetProperty("SignInvoiceResponse").GetProperty("properties").TryGetProperty("signerCertificateThumbprint", out _));

        var postSignOp = pathsElement.GetProperty("/api/v1/invoices/{id}/sign").GetProperty("post");
        Assert.False(string.IsNullOrWhiteSpace(postSignOp.GetProperty("summary").GetString()));
        var signResponses = postSignOp.GetProperty("responses");
        Assert.True(signResponses.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(signResponses.GetProperty("200").GetProperty("headers").TryGetProperty("ETag", out _));
        foreach (var status in new[] { "400", "401", "403", "404", "409", "413", "500", "503" })
        {
            Assert.True(signResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on POST /api/v1/invoices/{{id}}/sign.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }

        Assert.Contains("invoice.not_issued", signResponses.GetProperty("409").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("signing.key_unavailable", signResponses.GetProperty("503").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("signing.failed", signResponses.GetProperty("500").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("invoice.integrity_check_failed", signResponses.GetProperty("500").GetProperty("description").GetString()!, StringComparison.Ordinal);

        var getDocOp = pathsElement.GetProperty("/api/v1/invoices/{id}/signed-document").GetProperty("get");
        Assert.False(string.IsNullOrWhiteSpace(getDocOp.GetProperty("summary").GetString()));
        var docResponses = getDocOp.GetProperty("responses");
        var doc200 = docResponses.GetProperty("200");
        Assert.True(doc200.GetProperty("content").TryGetProperty("application/xml", out _));
        foreach (var expectedHeader in new[] { "Content-Disposition", "Cache-Control", "X-Content-Type-Options", "X-Document-Profile" })
        {
            Assert.True(doc200.GetProperty("headers").TryGetProperty(expectedHeader, out _), $"Expected header '{expectedHeader}' in 200 response of /signed-document.");
        }

        foreach (var status in new[] { "400", "401", "403", "404", "409", "500" })
        {
            Assert.True(docResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on GET /api/v1/invoices/{{id}}/signed-document.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }

        Assert.Contains("invoice.not_signed", docResponses.GetProperty("409").GetProperty("description").GetString()!, StringComparison.Ordinal);

        // 5b. Phase 7 Part B: POST /submit, GET /submission, GET /registration-receipt & additive DTO fields
        foreach (var additiveProp in new[] { "submittedAt", "registeredAt", "registrationReference", "rejectionCode" })
        {
            Assert.True(schemas.GetProperty("InvoiceDetailResponse").GetProperty("properties").TryGetProperty(additiveProp, out _), $"Expected '{additiveProp}' on InvoiceDetailResponse.");
            Assert.True(schemas.GetProperty("InvoiceSummaryResponse").GetProperty("properties").TryGetProperty(additiveProp, out _), $"Expected '{additiveProp}' on InvoiceSummaryResponse.");
        }

        Assert.False(schemas.GetProperty("InvoiceDetailResponse").GetProperty("properties").TryGetProperty("receipt", out _));
        Assert.False(schemas.GetProperty("InvoiceSummaryResponse").GetProperty("properties").TryGetProperty("receipt", out _));

        var postSubmitOp = pathsElement.GetProperty("/api/v1/invoices/{id}/submit").GetProperty("post");
        Assert.Contains("MOCK", postSubmitOp.GetProperty("summary").GetString()!, StringComparison.OrdinalIgnoreCase);
        var submitResponses = postSubmitOp.GetProperty("responses");
        Assert.True(submitResponses.GetProperty("202").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(submitResponses.GetProperty("202").GetProperty("headers").TryGetProperty("Location", out _));
        Assert.True(submitResponses.GetProperty("202").GetProperty("headers").TryGetProperty("ETag", out _));
        foreach (var status in new[] { "400", "401", "403", "404", "409", "413", "429", "500", "503" })
        {
            Assert.True(submitResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on POST /api/v1/invoices/{{id}}/submit.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }
        Assert.Contains("submission.already_submitted", submitResponses.GetProperty("409").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.True(submitResponses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));

        var postResubmitOp = pathsElement.GetProperty("/api/v1/invoices/{id}/submission/resubmit").GetProperty("post");
        Assert.Contains("Admin", postResubmitOp.GetProperty("summary").GetString()!, StringComparison.OrdinalIgnoreCase);
        var resubmitResponses = postResubmitOp.GetProperty("responses");
        Assert.True(resubmitResponses.GetProperty("202").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(resubmitResponses.GetProperty("202").GetProperty("headers").TryGetProperty("Location", out _));
        foreach (var status in new[] { "400", "401", "403", "404", "409", "413", "429", "500" })
        {
            Assert.True(resubmitResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on POST /api/v1/invoices/{{id}}/submission/resubmit.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }
        var resubmit409Desc = resubmitResponses.GetProperty("409").GetProperty("description").GetString()!;
        Assert.Contains("submission.not_resubmittable", resubmit409Desc, StringComparison.Ordinal);
        Assert.Contains("submission.max_resubmits_exceeded", resubmit409Desc, StringComparison.Ordinal);
        Assert.True(resubmitResponses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));

        var getSubmissionOp = pathsElement.GetProperty("/api/v1/invoices/{id}/submission").GetProperty("get");
        Assert.Contains("MOCK", getSubmissionOp.GetProperty("summary").GetString()!, StringComparison.OrdinalIgnoreCase);
        var subResponses = getSubmissionOp.GetProperty("responses");
        Assert.True(subResponses.GetProperty("200").GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(subResponses.GetProperty("200").GetProperty("headers").TryGetProperty("Cache-Control", out _));
        foreach (var status in new[] { "400", "401", "403", "404", "500" })
        {
            Assert.True(subResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on GET /api/v1/invoices/{{id}}/submission.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }

        var getReceiptOp = pathsElement.GetProperty("/api/v1/invoices/{id}/registration-receipt").GetProperty("get");
        Assert.Contains("MOCK", getReceiptOp.GetProperty("summary").GetString()!, StringComparison.OrdinalIgnoreCase);
        var receiptResponses = getReceiptOp.GetProperty("responses");
        var receipt200 = receiptResponses.GetProperty("200");
        Assert.True(receipt200.GetProperty("content").TryGetProperty("application/json", out _));
        foreach (var expectedHeader in new[] { "X-Mock-Ttn-Profile", "X-Mock-Ttn-Notice", "Cache-Control", "X-Content-Type-Options" })
        {
            Assert.True(receipt200.GetProperty("headers").TryGetProperty(expectedHeader, out _), $"Expected header '{expectedHeader}' in 200 response of /registration-receipt.");
        }
        foreach (var status in new[] { "400", "401", "403", "404", "409", "500" })
        {
            Assert.True(receiptResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on GET /api/v1/invoices/{{id}}/registration-receipt.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }
        Assert.Contains("invoice.not_registered", receiptResponses.GetProperty("409").GetProperty("description").GetString()!, StringComparison.Ordinal);

        var getPdfOp = pathsElement.GetProperty("/api/v1/invoices/{id}/pdf").GetProperty("get");
        Assert.Contains("MOCK", getPdfOp.GetProperty("summary").GetString()!, StringComparison.OrdinalIgnoreCase);
        var pdfResponses = getPdfOp.GetProperty("responses");
        var pdf200 = pdfResponses.GetProperty("200");
        Assert.True(pdf200.GetProperty("content").TryGetProperty("application/pdf", out var pdfMedia));
        Assert.Equal("binary", pdfMedia.GetProperty("schema").GetProperty("format").GetString());
        foreach (var expectedHeader in new[] { "Content-Disposition", "Cache-Control", "X-Content-Type-Options" })
        {
            Assert.True(pdf200.GetProperty("headers").TryGetProperty(expectedHeader, out _), $"Expected header '{expectedHeader}' in 200 response of /pdf.");
        }
        foreach (var status in new[] { "400", "401", "403", "404", "409", "422", "429", "500" })
        {
            Assert.True(pdfResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on GET /api/v1/invoices/{{id}}/pdf.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }
        Assert.Contains("invoice.draft_pdf_not_allowed", pdfResponses.GetProperty("409").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.Contains("documents.pdf_line_limit_exceeded", pdfResponses.GetProperty("422").GetProperty("description").GetString()!, StringComparison.Ordinal);
        Assert.True(pdfResponses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));

        var verifyAuditOp = pathsElement.GetProperty("/api/v1/audit/verify").GetProperty("get");
        var verifyResponses = verifyAuditOp.GetProperty("responses");
        var verify200 = verifyResponses.GetProperty("200");
        Assert.True(verify200.GetProperty("content").TryGetProperty("application/json", out _));
        Assert.True(verify200.GetProperty("headers").TryGetProperty("Cache-Control", out _));
        foreach (var status in new[] { "401", "403", "429", "500" })
        {
            Assert.True(verifyResponses.TryGetProperty(status, out var respObj), $"Expected status '{status}' on GET /api/v1/audit/verify.");
            Assert.True(respObj.GetProperty("content").TryGetProperty("application/problem+json", out _));
        }
        Assert.True(verifyResponses.GetProperty("429").GetProperty("headers").TryGetProperty("Retry-After", out _));

        // 6. Honesty assertion across all OpenAPI string fields: banned compliance terms may appear ONLY when explicitly negated
        var unnegatedViolations = FindUnnegatedComplianceClaimsInOpenApiJson(root);
        Assert.Empty(unnegatedViolations);

        // No Swagger UI assemblies loaded
        var loadedAssemblies = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetName().Name ?? string.Empty);
        Assert.DoesNotContain(loadedAssemblies, name => name.Contains("Swashbuckle", StringComparison.OrdinalIgnoreCase) || name.Contains("SwaggerUI", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ProductionHost_OpenApiRouteIsNotMapped_AndReturns404()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        Assert.DoesNotContain(
            endpointDataSource.Endpoints.OfType<RouteEndpoint>(),
            e => (e.RoutePattern.RawText ?? string.Empty).Contains("openapi", StringComparison.OrdinalIgnoreCase));

        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "prod-openapi@tenant.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            token = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestingHost_OpenApiRouteRemainsAvailable()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Testing");
        });

        var client = factory.CreateClient();
        var response = await client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "/")
        {
            return "/";
        }

        var normalized = "/" + raw.Trim('/');
        return normalized.TrimEnd('/');
    }

    [Fact]
    public void OpenApiHonestyCheck_DetectsPositiveComplianceClaim_AndAllowsNegatedNotice()
    {
        using var positiveDoc = JsonDocument.Parse("""
        {
          "summary": "Generates a TEIF-compliant document.",
          "description": "Signed with qualified XAdES signature."
        }
        """);
        var violations = FindUnnegatedComplianceClaimsInOpenApiJson(positiveDoc.RootElement);
        Assert.Equal(3, violations.Count);

        using var negatedDoc = JsonDocument.Parse("""
        {
          "summary": "Generates placeholder XML (NOT TEIF-compliant, NOT XAdES, NOT qualified, NOT TTN-accepted)."
        }
        """);
        Assert.Empty(FindUnnegatedComplianceClaimsInOpenApiJson(negatedDoc.RootElement));
    }

    private static List<string> FindUnnegatedComplianceClaimsInOpenApiJson(JsonElement element)
    {
        var violations = new List<string>();
        CollectViolationsRecursive(element, violations);
        return violations;
    }

    private static void CollectViolationsRecursive(JsonElement element, List<string> violations)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString() ?? string.Empty;
                foreach (var term in new[] { "TEIF-compliant", "XAdES", "qualified" })
                {
                    foreach (Match match in Regex.Matches(text, Regex.Escape(term), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    {
                        var prefixStart = Math.Max(0, match.Index - 20);
                        var prefix = text[prefixStart..match.Index];
                        if (!Regex.IsMatch(prefix, @"\bnot(?:\s+a|\s+yet)?\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                        {
                            violations.Add($"Unnegated term '{match.Value}' in: {text}");
                        }
                    }
                }

                break;

            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    CollectViolationsRecursive(prop.Value, violations);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    CollectViolationsRecursive(item, violations);
                }

                break;
        }
    }
}
