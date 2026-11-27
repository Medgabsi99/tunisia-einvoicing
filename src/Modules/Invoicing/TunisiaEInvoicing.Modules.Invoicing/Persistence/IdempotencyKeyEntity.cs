namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Persists HTTP POST idempotency metadata per tenant without storing request/response bodies or customer PII.
/// </summary>
internal sealed class IdempotencyKeyEntity
{
    public TenantId TenantId { get; private set; }
    public string Key { get; private set; }
    public string Method { get; private set; }
    public string RouteTemplate { get; private set; }
    public string RequestHash { get; private set; }
    public int ResponseStatus { get; private set; }
    public Guid ResourceId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset ExpiresAt { get; private set; }

#pragma warning disable CS8618
    private IdempotencyKeyEntity() { }
#pragma warning restore CS8618

    public IdempotencyKeyEntity(
        TenantId tenantId,
        string key,
        string method,
        string routeTemplate,
        string requestHash,
        int responseStatus,
        Guid resourceId,
        DateTimeOffset createdAt,
        DateTimeOffset expiresAt)
    {
        TenantId = tenantId;
        Key = key;
        Method = method;
        RouteTemplate = routeTemplate;
        RequestHash = requestHash;
        ResponseStatus = responseStatus;
        ResourceId = resourceId;
        CreatedAt = createdAt;
        ExpiresAt = expiresAt;
    }
}
