namespace TunisiaEInvoicing.Infrastructure.Shared;

using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

/// <summary>
/// Resolves tenant identity exclusively from the authenticated principal's 'tenant_id' claim (ADR 0005).
/// Disables fallback to DevTenantContext when an authenticated principal is present.
/// In Development environment only, falls back to DevTenantContext.DefaultTenantId when unauthenticated.
/// In all other environments, throws InvalidOperationException when no authenticated tenant is present.
/// Never reads tenant identity from HTTP headers, query strings, or request bodies.
/// </summary>
public sealed class ClaimsTenantContext : ITenantContext
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly IHostEnvironment? _environment;

    public ClaimsTenantContext(IHttpContextAccessor httpContextAccessor, IHostEnvironment? environment = null)
    {
        _httpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        _environment = environment;
    }

    public TenantId CurrentTenantId
    {
        get
        {
            var user = _httpContextAccessor.HttpContext?.User;
            if (user?.Identity?.IsAuthenticated == true)
            {
                var claim = user.FindFirst("tenant_id");
                if (claim is not null && Guid.TryParse(claim.Value, out var tenantGuid) && tenantGuid != Guid.Empty)
                {
                    return new TenantId(tenantGuid);
                }

                throw new InvalidOperationException("Authenticated user has missing or invalid 'tenant_id' claim.");
            }

            // In Development environment only, allow fallback to DevTenantContext.DefaultTenantId if unauthenticated
            if (_environment?.IsDevelopment() == true)
            {
                return DevTenantContext.DefaultTenantId;
            }

            throw new InvalidOperationException("No authenticated user with tenant context is present.");
        }
    }
}
