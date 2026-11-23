namespace TunisiaEInvoicing.Modules.Taxation;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Value object representing a Tunisian fiscal registration number (Matricule Fiscal).
/// [REPORTED A10]: Structure consists of 7 digits, check letter, VAT code, category, and 3-digit establishment code.
/// Canonical format: NNNNNNN/K/V/C/EEE.
/// Scope limits: Validates structure and allowed alphabet sets. Check-letter algorithm is isolated behind
/// IMatriculeFiscalCheckStrategy pending official specification [OPEN question 6].
/// </summary>
internal sealed class MatriculeFiscal : IEquatable<MatriculeFiscal>
{
    // 23 Latin uppercase letters excluding I, O, U [REPORTED A10]
    private static readonly HashSet<char> ValidCheckLetters =
    [
        'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'J', 'K', 'L', 'M',
        'N', 'P', 'Q', 'R', 'S', 'T', 'V', 'W', 'X', 'Y', 'Z'
    ];

    // VAT code in {A, B, P, D, N} [REPORTED A10]
    private static readonly HashSet<char> ValidVatCodes = ['A', 'B', 'P', 'D', 'N'];

    // Category in {M, C, P, N, E} [REPORTED A10]
    private static readonly HashSet<char> ValidCategories = ['M', 'C', 'P', 'N', 'E'];

    private MatriculeFiscal(
        string identifier,
        char checkLetter,
        char vatCode,
        char category,
        string establishmentCode)
    {
        Identifier = identifier;
        CheckLetter = checkLetter;
        VatCode = vatCode;
        Category = category;
        EstablishmentCode = establishmentCode;
        Value = $"{identifier}/{checkLetter}/{vatCode}/{category}/{establishmentCode}";
    }

    public string Value { get; }
    public string Identifier { get; }
    public char CheckLetter { get; }
    public char VatCode { get; }
    public char Category { get; }
    public string EstablishmentCode { get; }

    public static MatriculeFiscal Parse(string input, IMatriculeFiscalCheckStrategy? checkStrategy = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(input);

        var trimmed = input.Trim();

        string identifier;
        char checkLetter;
        char vatCode;
        char category;
        string establishmentCode;

        if (trimmed.Length == 13)
        {
            // Compact format: NNNNNNNKVCEEE
            identifier = trimmed[..7];
            checkLetter = char.ToUpperInvariant(trimmed[7]);
            vatCode = char.ToUpperInvariant(trimmed[8]);
            category = char.ToUpperInvariant(trimmed[9]);
            establishmentCode = trimmed[10..13];
        }
        else if (trimmed.Length == 17)
        {
            // Slashed format: NNNNNNN/K/V/C/EEE
            if (trimmed[7] != '/' || trimmed[9] != '/' || trimmed[11] != '/' || trimmed[13] != '/')
            {
                throw new MatriculeFiscalException(
                    $"Matricule Fiscal '{input}' is not in valid slash-separated format 'NNNNNNN/K/V/C/EEE'.");
            }

            identifier = trimmed[..7];
            checkLetter = char.ToUpperInvariant(trimmed[8]);
            vatCode = char.ToUpperInvariant(trimmed[10]);
            category = char.ToUpperInvariant(trimmed[12]);
            establishmentCode = trimmed[14..17];
        }
        else
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal '{input}' has invalid length {trimmed.Length}. Expected 13 (compact) or 17 (slashed) characters.");
        }

        if (identifier.Length != 7 || !identifier.All(char.IsAsciiDigit))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal identifier '{identifier}' must consist of exactly 7 digits.");
        }

        if (establishmentCode.Length != 3 || !establishmentCode.All(char.IsAsciiDigit))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal establishment code '{establishmentCode}' must consist of exactly 3 digits.");
        }

        if (!ValidCheckLetters.Contains(checkLetter))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal check letter '{checkLetter}' is invalid. Must be one of the 23 letters excluding I, O, U.");
        }

        if (!ValidVatCodes.Contains(vatCode))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal VAT code '{vatCode}' is invalid. Allowed values are: A, B, P, D, N.");
        }

        if (!ValidCategories.Contains(category))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal category '{category}' is invalid. Allowed values are: M, C, P, N, E.");
        }

        var strategy = checkStrategy ?? DefaultMatriculeFiscalCheckStrategy.Instance;
        if (!strategy.IsValidCheckLetter(identifier, checkLetter))
        {
            throw new MatriculeFiscalException(
                $"Matricule Fiscal check letter '{checkLetter}' failed validation for identifier '{identifier}'.");
        }

        return new MatriculeFiscal(identifier, checkLetter, vatCode, category, establishmentCode);
    }

    public static bool TryParse(
        string? input,
        [NotNullWhen(true)] out MatriculeFiscal? matriculeFiscal,
        IMatriculeFiscalCheckStrategy? checkStrategy = null)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            matriculeFiscal = null;
            return false;
        }

        try
        {
            matriculeFiscal = Parse(input, checkStrategy);
            return true;
        }
        catch (MatriculeFiscalException)
        {
            matriculeFiscal = null;
            return false;
        }
    }

    public override string ToString() => Value;

    public bool Equals(MatriculeFiscal? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return string.Equals(Value, other.Value, StringComparison.Ordinal);
    }

    public override bool Equals(object? obj) =>
        Equals(obj as MatriculeFiscal);

    public override int GetHashCode() =>
        StringComparer.Ordinal.GetHashCode(Value);

    public static bool operator ==(MatriculeFiscal? left, MatriculeFiscal? right) =>
        Equals(left, right);

    public static bool operator !=(MatriculeFiscal? left, MatriculeFiscal? right) =>
        !Equals(left, right);
}
