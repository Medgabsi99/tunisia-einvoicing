namespace TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Result of validating and normalizing a Matricule Fiscal string.
/// </summary>
/// <param name="IsValid">True if the input is structurally valid and passed check-strategy verification.</param>
/// <param name="CanonicalValue">The normalized 17-character canonical format (NNNNNNN/K/V/C/EEE), or null if invalid.</param>
/// <param name="Error">Validation failure reason, or null if valid.</param>
public sealed record MatriculeFiscalValidationResult(
    bool IsValid,
    string? CanonicalValue,
    string? Error);

/// <summary>
/// Public contract for validating and normalizing Tunisian tax identification numbers (Matricule Fiscal).
/// Allows other modules (such as Invoicing) to validate tax identifiers without depending on internal Taxation domain types.
/// </summary>
public interface IMatriculeFiscalValidator
{
    MatriculeFiscalValidationResult Validate(string? input);
}
