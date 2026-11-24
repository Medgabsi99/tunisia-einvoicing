namespace TunisiaEInvoicing.Modules.Taxation;

using TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Implementation of IMatriculeFiscalValidator using internal MatriculeFiscal value object and check strategy.
/// </summary>
internal sealed class MatriculeFiscalValidator : IMatriculeFiscalValidator
{
    private readonly IMatriculeFiscalCheckStrategy _checkStrategy;

    public MatriculeFiscalValidator(IMatriculeFiscalCheckStrategy checkStrategy)
    {
        _checkStrategy = checkStrategy;
    }

    public MatriculeFiscalValidationResult Validate(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new MatriculeFiscalValidationResult(false, null, "Matricule Fiscal cannot be null or empty.");
        }

        try
        {
            var parsed = MatriculeFiscal.Parse(input, _checkStrategy);
            return new MatriculeFiscalValidationResult(true, parsed.Value, null);
        }
        catch (MatriculeFiscalException ex)
        {
            return new MatriculeFiscalValidationResult(false, null, ex.Message);
        }
    }
}
