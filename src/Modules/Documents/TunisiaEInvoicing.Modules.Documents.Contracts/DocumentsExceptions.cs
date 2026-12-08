namespace TunisiaEInvoicing.Modules.Documents.Contracts;

using System;

public sealed class InvoicePdfGenerationException : Exception
{
    public const string ErrorCode = "server.internal_error";

    public InvoicePdfGenerationException()
        : base("Unexpected failure while generating the invoice PDF.")
    {
    }

    public InvoicePdfGenerationException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

public sealed class InvoicePdfLineLimitExceededException : Exception
{
    public const string ErrorCode = "documents.pdf_line_limit_exceeded";

    public int MaxLines { get; }

    public InvoicePdfLineLimitExceededException(int maxLines)
        : base($"PDF generation cannot render more than {maxLines} invoice lines.")
    {
        MaxLines = maxLines;
    }
}
