namespace TunisiaEInvoicing.Modules.Identity.Contracts;

using System.Text.Json.Serialization;

public sealed record UserDto(
    Guid Id,
    Guid TenantId,
    string Email,
    [property: JsonConverter(typeof(JsonStringEnumConverter<UserRole>))] UserRole Role,
    bool IsActive,
    DateTimeOffset CreatedAt);
