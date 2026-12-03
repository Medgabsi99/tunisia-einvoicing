namespace TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

using System.Collections.Generic;

/// <summary>
/// Machine-readable XSD / XML validation error without raw XML body or PII values.
/// </summary>
public sealed record TeifValidationError(
    string Code,
    string Message);

/// <summary>
/// Outcome of placeholder XSD validation.
/// </summary>
public sealed record TeifValidationResult(
    bool IsValid,
    IReadOnlyList<TeifValidationError> Errors)
{
    public static TeifValidationResult Valid() => new(true, []);
}

/// <summary>
/// Validates serialized placeholder XML against the embedded placeholder XSD schema.
/// Rejects DTDs, external entities, and schema violations without exposing XML content or PII.
/// </summary>
public interface ITeifSchemaValidator
{
    TeifValidationResult Validate(byte[] xmlBytes);
}
