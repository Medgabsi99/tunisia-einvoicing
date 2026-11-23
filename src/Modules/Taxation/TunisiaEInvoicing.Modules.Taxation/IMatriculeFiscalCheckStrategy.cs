namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Strategy for validating the check letter (clef de contrôle) of a Tunisian Matricule Fiscal.
/// [ASSUMPTION A10 / OPEN question 6]: Algorithm is deferred to this strategy abstraction because secondary sources
/// report conflicting or unverified mod-23 mappings that do not match observed examples.
/// </summary>
internal interface IMatriculeFiscalCheckStrategy
{
    bool IsValidCheckLetter(string identifierDigits, char checkLetter);
}
