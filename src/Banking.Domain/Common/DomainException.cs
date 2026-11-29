namespace Banking.Domain.Common;

public class DomainException : Exception
{
    public string Code { get; }
    public string ErrorCode => Code;
    public int HttpStatusCode { get; }

    public DomainException(string code, string message, int httpStatusCode = 400) : base(message)
    {
        Code = code;
        HttpStatusCode = httpStatusCode != 400 ? httpStatusCode : InferStatusCode(code);
    }

    private static int InferStatusCode(string code) => code switch
    {
        "ACCOUNT_NOT_FOUND" or "DEVICE_NOT_FOUND" or "FAMILY_NOT_FOUND" or "UNKNOWN_TRANSFER" => 404,
        "IDEMPOTENCY_CONFLICT" or "IDEMPOTENCY_PAYLOAD_MISMATCH" or "CONFLICTING_SETTLEMENT" or "CONFLICTING_REJECTION" => 409,
        "STEP_UP_REQUIRED" => 403,
        "INVALID_SIGNATURE" or "DEVICE_MISMATCH" or "TOKEN_REUSE_COMPROMISE" or "TOKEN_REUSE_DETECTED" or "REFRESH_EXPIRED" or "SESSION_REVOKED" or "INVALID_REFRESH_TOKEN" => 401,
        _ => 400
    };
}

public sealed class StepUpRequiredException : DomainException
{
    public Guid ChallengeId { get; }
    public string Nonce { get; }
    public string CanonicalPayload { get; }
    public DateTimeOffset ExpiresAt { get; }

    public StepUpRequiredException(Guid challengeId, string nonce, string canonicalPayload, DateTimeOffset expiresAt)
        : base("STEP_UP_REQUIRED", "Dynamic-linked step-up challenge required.", 403)
    {
        ChallengeId = challengeId;
        Nonce = nonce;
        CanonicalPayload = canonicalPayload;
        ExpiresAt = expiresAt;
    }
}
