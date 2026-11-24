namespace TunisiaEInvoicing.Taxation.UnitTests;

using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class MatriculeFiscalTests
{
    [Fact]
    public void MatriculeFiscal_ValidCompact_ParsesAndNormalizesToSlashedCanonical()
    {
        // 13 characters: 7 digits (1234567) + check (A) + vat (A) + category (M) + 3 digits (000)
        const string compactInput = "1234567AAM000";

        var matricule = MatriculeFiscal.Parse(compactInput);

        Assert.Equal("1234567/A/A/M/000", matricule.Value);
        Assert.Equal("1234567", matricule.Identifier);
        Assert.Equal('A', matricule.CheckLetter);
        Assert.Equal('A', matricule.VatCode);
        Assert.Equal('M', matricule.Category);
        Assert.Equal("000", matricule.EstablishmentCode);
    }

    [Fact]
    public void MatriculeFiscal_CompactLowercase_NormalizesToUppercaseCanonical()
    {
        const string compactLowercase = "1234567aam000";

        var matricule = MatriculeFiscal.Parse(compactLowercase);

        Assert.Equal("1234567/A/A/M/000", matricule.Value);
        Assert.Equal('A', matricule.CheckLetter);
        Assert.Equal('A', matricule.VatCode);
        Assert.Equal('M', matricule.Category);
    }

    [Fact]
    public void MatriculeFiscal_WhitespaceTrimming_ParsesSuccessfully()
    {
        const string whitespacePadded = "   1234567/A/A/M/000   \t\n";

        var matricule = MatriculeFiscal.Parse(whitespacePadded);

        Assert.Equal("1234567/A/A/M/000", matricule.Value);
    }

    [Fact]
    public void MatriculeFiscal_ValidSlashed_ParsesCanonical()
    {
        // 17 characters in canonical form: NNNNNNN/K/V/C/EEE
        const string slashedInput = "7654321/B/B/C/001";

        var matricule = MatriculeFiscal.Parse(slashedInput);

        Assert.Equal("7654321/B/B/C/001", matricule.Value);
        Assert.Equal("7654321", matricule.Identifier);
        Assert.Equal('B', matricule.CheckLetter);
        Assert.Equal('B', matricule.VatCode);
        Assert.Equal('C', matricule.Category);
        Assert.Equal("001", matricule.EstablishmentCode);
    }

    [Fact]
    public void MatriculeFiscal_LowercaseInput_NormalizesToUppercaseCanonical()
    {
        const string lowercaseInput = "1234567/a/a/m/000";

        var matricule = MatriculeFiscal.Parse(lowercaseInput);

        Assert.Equal("1234567/A/A/M/000", matricule.Value);
        Assert.Equal('A', matricule.CheckLetter);
        Assert.Equal('A', matricule.VatCode);
        Assert.Equal('M', matricule.Category);
    }

    [Theory]
    [InlineData("1234567/I/A/M/000")] // Letter 'I' excluded from 23-letter alphabet
    [InlineData("1234567/O/A/M/000")] // Letter 'O' excluded from 23-letter alphabet
    [InlineData("1234567/U/A/M/000")] // Letter 'U' excluded from 23-letter alphabet
    [InlineData("1234567/1/A/M/000")] // Digit as check letter
    public void MatriculeFiscal_InvalidCheckLetter_ThrowsMatriculeFiscalException(string input)
    {
        var exception = Assert.Throws<MatriculeFiscalException>(() => MatriculeFiscal.Parse(input));
        Assert.Contains("check letter", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("1234567/A/C/M/000")] // 'C' is not in {A, B, P, D, N}
    [InlineData("1234567/A/X/M/000")] // 'X' is not in {A, B, P, D, N}
    [InlineData("1234567/A/1/M/000")] // Digit
    public void MatriculeFiscal_InvalidVatCode_ThrowsMatriculeFiscalException(string input)
    {
        var exception = Assert.Throws<MatriculeFiscalException>(() => MatriculeFiscal.Parse(input));
        Assert.Contains("VAT code", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("1234567/A/A/A/000")] // 'A' is not in {M, C, P, N, E}
    [InlineData("1234567/A/A/Z/000")] // 'Z' is not in {M, C, P, N, E}
    [InlineData("1234567/A/A/2/000")] // Digit
    public void MatriculeFiscal_InvalidCategory_ThrowsMatriculeFiscalException(string input)
    {
        var exception = Assert.Throws<MatriculeFiscalException>(() => MatriculeFiscal.Parse(input));
        Assert.Contains("category", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("123456")]            // 6 chars (too short)
    [InlineData("1234567AAM00")]       // 12 chars
    [InlineData("1234567AAM0000")]     // 14 chars
    [InlineData("1234567/A/A/M/00")]   // 16 chars
    [InlineData("1234567/A/A/M/0000")] // 18 chars
    public void MatriculeFiscal_InvalidLength_ThrowsMatriculeFiscalException(string input)
    {
        var exception = Assert.Throws<MatriculeFiscalException>(() => MatriculeFiscal.Parse(input));
        Assert.Contains("invalid length", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("INVALID_FORMAT")]
    [InlineData("1234567/I/A/M/000")]
    public void MatriculeFiscal_TryParse_ReturnsFalseOnInvalidInputs(string? input)
    {
        var result = MatriculeFiscal.TryParse(input, out var matricule);

        Assert.False(result);
        Assert.Null(matricule);
    }

    [Fact]
    public void MatriculeFiscal_CheckStrategyCalled_InvokesStrategyAndThrowsIfRejected()
    {
        var strategy = new SpyCheckStrategy { ReturnValue = false };

        var exception = Assert.Throws<MatriculeFiscalException>(() =>
            MatriculeFiscal.Parse("1234567/A/A/M/000", strategy));

        Assert.True(strategy.Called);
        Assert.Equal("1234567", strategy.CapturedIdentifier);
        Assert.Equal('A', strategy.CapturedCheckLetter);
        Assert.Contains("failed validation", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MatriculeFiscal_DefaultStrategy_AcceptsStructurallyValidMatricule()
    {
        const string input = "1234567/A/A/M/000";

        var success = MatriculeFiscal.TryParse(input, out var matricule);

        Assert.True(success);
        Assert.NotNull(matricule);
        Assert.Equal("1234567/A/A/M/000", matricule.Value);
    }

    [Fact]
    public void MatriculeFiscalValidator_ValidInput_ReturnsCanonicalValue()
    {
        var validator = new MatriculeFiscalValidator(DefaultMatriculeFiscalCheckStrategy.Instance);

        var result = validator.Validate("1234567aam000");

        Assert.True(result.IsValid);
        Assert.Equal("1234567/A/A/M/000", result.CanonicalValue);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData(null, "cannot be null or empty")]
    [InlineData("", "cannot be null or empty")]
    [InlineData("   ", "cannot be null or empty")]
    [InlineData("1234567/I/A/M/000", "check letter")]
    [InlineData("1234567/A/X/M/000", "VAT code")]
    [InlineData("1234567", "invalid length")]
    public void MatriculeFiscalValidator_InvalidInput_ReturnsError(string? input, string expectedErrorSubstring)
    {
        var validator = new MatriculeFiscalValidator(DefaultMatriculeFiscalCheckStrategy.Instance);

        var result = validator.Validate(input);

        Assert.False(result.IsValid);
        Assert.Null(result.CanonicalValue);
        Assert.NotNull(result.Error);
        Assert.Contains(expectedErrorSubstring, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MatriculeFiscalValidator_FailingCheckStrategy_ReturnsError()
    {
        var strategy = new SpyCheckStrategy { ReturnValue = false };
        var validator = new MatriculeFiscalValidator(strategy);

        var result = validator.Validate("1234567/A/A/M/000");

        Assert.False(result.IsValid);
        Assert.Null(result.CanonicalValue);
        Assert.Contains("failed validation", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SpyCheckStrategy : IMatriculeFiscalCheckStrategy
    {
        public bool Called { get; private set; }
        public string? CapturedIdentifier { get; private set; }
        public char CapturedCheckLetter { get; private set; }
        public bool ReturnValue { get; init; } = true;

        public bool IsValidCheckLetter(string identifierDigits, char checkLetter)
        {
            Called = true;
            CapturedIdentifier = identifierDigits;
            CapturedCheckLetter = checkLetter;
            return ReturnValue;
        }
    }
}
