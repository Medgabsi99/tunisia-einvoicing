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

public sealed class SubmissionNotResubmittableException : Exception
{
    public const string ErrorCode = "submission.not_resubmittable";

    public string CurrentState { get; }
    public string Code { get; } = ErrorCode;

    public SubmissionNotResubmittableException(string currentState)
        : base($"Submission cannot be resubmitted in '{currentState}' state; only DeadLettered submissions can be resubmitted.")
    {
        CurrentState = currentState;
    }
}

public sealed class SubmissionMaxResubmitsExceededException : Exception
{
    public const string ErrorCode = "submission.max_resubmits_exceeded";

    public int MaxResubmits { get; }
    public string Code { get; } = ErrorCode;

    public SubmissionMaxResubmitsExceededException(int maxResubmits)
        : base($"Maximum number of manual resubmits ({maxResubmits}) has been exceeded for this invoice.")
    {
        MaxResubmits = maxResubmits;
    }
}
