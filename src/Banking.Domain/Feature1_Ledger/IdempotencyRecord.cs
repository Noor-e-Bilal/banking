using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

public enum IdempotencyStatus
{
    InProgress = 1,
    Completed = 2
}

/// <summary>
/// Stores client-generated idempotency keys alongside a SHA-256 request fingerprint
/// to prevent duplicate money movement on network retries while rejecting payload tampering.
/// </summary>
public sealed class IdempotencyRecord
{
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string RequestHash { get; private set; } = string.Empty;
    public IdempotencyStatus Status { get; private set; }
    public int? ResponseCode { get; private set; }
    public string? ResponseBodyJson { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    private IdempotencyRecord() { } // For EF Core

    public IdempotencyRecord(string idempotencyKey, string requestHash)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new DomainException("MISSING_IDEMPOTENCY_KEY", "Idempotency key is required.");

        IdempotencyKey = idempotencyKey.Trim();
        RequestHash = requestHash;
        Status = IdempotencyStatus.InProgress;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void EnsureMatchingPayload(string incomingHash)
    {
        if (!string.Equals(RequestHash, incomingHash, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("IDEMPOTENCY_PAYLOAD_MISMATCH",
                $"Idempotency-Key '{IdempotencyKey}' was already used with a different request payload.");
    }

    public void MarkCompleted(int responseCode, string responseBodyJson)
    {
        Status = IdempotencyStatus.Completed;
        ResponseCode = responseCode;
        ResponseBodyJson = responseBodyJson;
    }
}
