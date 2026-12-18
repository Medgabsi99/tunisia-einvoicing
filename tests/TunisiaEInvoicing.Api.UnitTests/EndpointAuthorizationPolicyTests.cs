namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

public sealed class EndpointAuthorizationPolicyTests
{
    private static readonly HashSet<string> ProductionAnonymousAllowList = new(StringComparer.OrdinalIgnoreCase)
    {
        "/",
        "/health",
        "/health/live",
        "/health/ready",
        "/api/v1/auth/login"
    };

    [Fact]
    public void ProductionHost_AllEndpointsOutsideAllowList_HaveExplicitAuthorizationPolicy()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        var violations = FindEndpointsMissingExplicitPolicy(endpointDataSource.Endpoints, ProductionAnonymousAllowList);

        Assert.Empty(violations);
    }

    [Fact]
    public void DevelopmentHost_AllInvoiceAuditAndAuthMeEndpoints_HaveExplicitAuthorizationPolicy()
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Development");
        });

        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        var protectedAppEndpoints = endpointDataSource.Endpoints
            .OfType<RouteEndpoint>()
            .Where(e =>
            {
                var path = NormalizeRoute(e.RoutePattern.RawText);
                return path.StartsWith("/api/v1/invoices", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/v1/audit", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/api/v1/tenant", StringComparison.OrdinalIgnoreCase)
                    || path.Equals("/api/v1/auth/me", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();

        Assert.NotEmpty(protectedAppEndpoints);
        var violations = FindEndpointsMissingExplicitPolicy(protectedAppEndpoints, ProductionAnonymousAllowList);
        Assert.Empty(violations);

        var signEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/sign", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(signEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:issue");

        var downloadEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/signed-document", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(downloadEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:read");

        var submitEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/submit", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(submitEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:issue");

        var resubmitEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/submission/resubmit", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("POST", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(resubmitEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "submission:resubmit");

        var submissionStatusEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/submission", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(submissionStatusEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:read");

        var receiptEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/registration-receipt", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(receiptEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:read");

        var pdfEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/invoices/{id}/pdf", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(pdfEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "invoice:read");

        var auditVerifyEndpoint = Assert.Single(
            protectedAppEndpoints,
            e => NormalizeRoute(e.RoutePattern.RawText).Equals("/api/v1/audit/verify", StringComparison.OrdinalIgnoreCase)
                 && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains("GET", StringComparer.OrdinalIgnoreCase) ?? false));
        Assert.Contains(auditVerifyEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), a => a.Policy == "audit:read");
    }

    [Fact]
    public void ProofOfPolicyCheck_DetectsEndpointWithoutAuthorizationMetadataOrExplicitPolicy()
    {
        var unguardedEndpoint = new RouteEndpoint(
            _ => System.Threading.Tasks.Task.CompletedTask,
            RoutePatternFactory.Parse("/api/v1/unguarded"),
            order: 0,
            metadata: new EndpointMetadataCollection(),
            displayName: "UnguardedRoute");

        var authWithoutNamedPolicyEndpoint = new RouteEndpoint(
            _ => System.Threading.Tasks.Task.CompletedTask,
            RoutePatternFactory.Parse("/api/v1/no-policy-name"),
            order: 0,
            metadata: new EndpointMetadataCollection(new AuthorizeAttribute()),
            displayName: "NoNamedPolicyRoute");

        var violations = FindEndpointsMissingExplicitPolicy(
            [unguardedEndpoint, authWithoutNamedPolicyEndpoint],
            ProductionAnonymousAllowList);

        Assert.Equal(2, violations.Count);
        Assert.Contains(violations, v => v.Contains("/api/v1/unguarded", StringComparison.Ordinal));
        Assert.Contains(violations, v => v.Contains("/api/v1/no-policy-name", StringComparison.Ordinal));
    }

    internal static List<string> FindEndpointsMissingExplicitPolicy(
        IEnumerable<Endpoint> endpoints,
        ISet<string> allowList)
    {
        var violations = new List<string>();

        foreach (var routeEndpoint in endpoints.OfType<RouteEndpoint>())
        {
            var route = NormalizeRoute(routeEndpoint.RoutePattern.RawText);
            var hasAllowAnonymous = routeEndpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;

            if (allowList.Contains(route))
            {
                if (!hasAllowAnonymous)
                {
                    violations.Add($"Allow-listed route '{route}' does not have IAllowAnonymous metadata.");
                }

                continue;
            }

            if (hasAllowAnonymous)
            {
                violations.Add($"Non-allow-listed route '{route}' unexpectedly allows anonymous access.");
                continue;
            }

            var authData = routeEndpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
            if (authData.Count == 0)
            {
                violations.Add($"Route '{route}' lacks authorization metadata.");
                continue;
            }

            if (!authData.Any(a => !string.IsNullOrWhiteSpace(a.Policy)))
            {
                violations.Add($"Route '{route}' lacks an explicit named authorization policy.");
            }
        }

        return violations;
    }

    private static string NormalizeRoute(string? rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return "/";
        }

        var trimmed = "/" + rawText.Trim().TrimStart('/');
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }
}
