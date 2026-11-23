namespace TunisiaEInvoicing.Modules.Taxation;

/// <summary>
/// Exception thrown when a Matricule Fiscal fails structural or check-letter validation.
/// </summary>
internal sealed class MatriculeFiscalException : Exception
{
    public MatriculeFiscalException(string message) : base(message)
    {
    }
}
