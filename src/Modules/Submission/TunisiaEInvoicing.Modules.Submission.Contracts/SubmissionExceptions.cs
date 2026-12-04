namespace TunisiaEInvoicing.Modules.Submission.Contracts;

using System;

public sealed class SubmissionNotFoundException : Exception
{
    public const string ErrorCode = "submission.not_found";

    public string Code { get; } = ErrorCode;

    public SubmissionNotFoundException()
        : base("Submission record was not found.")
    {
    }
}

public sealed class SubmissionInvoiceNotFoundException : Exception
{
    public const string ErrorCode = "invoice.not_found";

    public string Code { get; } = ErrorCode;

    public SubmissionInvoiceNotFoundException()
        : base("Invoice was not found.")
    {
    }
}

public sealed class SubmissionNotSignedException : Exception
{
    public const string ErrorCode = "submission.not_signed";

    public string CurrentStatus { get; }
    public string Code { get; } = ErrorCode;

    public SubmissionNotSignedException(string currentStatus)
        : base($"Invoice cannot be queued for submission in '{currentStatus}' state; it must be 'Signed'.")
    {
        CurrentStatus = currentStatus;
    }
}

public sealed class SubmissionAlreadySubmittedException : Exception
{
    public const string ErrorCode = "submission.already_submitted";

    public string Code { get; } = ErrorCode;

    public SubmissionAlreadySubmittedException()
        : base("Invoice has already been queued or submitted.")
    {
    }
}

public sealed class SubmissionSignerIdentityMissingException : Exception
{
    public const string ErrorCode = "submission.signer_identity_missing";

    public string Code { get; } = ErrorCode;

    public SubmissionSignerIdentityMissingException()
        : base("Signed invoice is missing persisted signer certificate identity.")
    {
    }
}

public sealed class SubmissionGatewayUnavailableException : Exception
{
    public const string ErrorCode = "submission.gateway_unavailable";

    public string Code { get; } = ErrorCode;

    public SubmissionGatewayUnavailableException()
        : base("TTN submission gateway is temporarily unavailable.")
    {
    }
}
