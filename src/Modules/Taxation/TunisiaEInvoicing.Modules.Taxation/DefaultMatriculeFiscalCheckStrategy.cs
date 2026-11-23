namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Default permissive check strategy that accepts any check letter belonging to the valid 23-letter alphabet.
/// [ASSUMPTION A10 / OPEN question 6]: Check-letter algorithm is not implemented until official specification
/// and verified test vectors are supplied.
/// </summary>
internal sealed class DefaultMatriculeFiscalCheckStrategy : IMatriculeFiscalCheckStrategy
{
    public static readonly DefaultMatriculeFiscalCheckStrategy Instance = new();

    public bool IsValidCheckLetter(string identifierDigits, char checkLetter)
    {
        // Permissive: returns true because the check letter has already been structurally verified
        // against the valid 23-letter alphabet (A-Z excluding I, O, U).
        return true;
    }
}
