using Banking.Domain.Common;

namespace Banking.Domain.Feature2_ExternalTransfers;

/// <summary>
/// Monotonic payment state machine for external rail transfers (e.g., Raast / ACH / RTGS).
/// Handles:
/// 1. Transit reservation before rail submission.
/// 2. UNKNOWN state on rail timeouts (never blind-reversing).
/// 3. Out-of-order webhooks (SETTLED arriving before ACCEPTED) via monotonic precedence.
/// 4. Exponential backoff with jitter for status inquiry polling.
/// </summary>
public sealed class ExternalTransfer
{
    public Guid TransferId { get; private set; }
    public string EndToEndId { get; private set; } = string.Empty;
    public Guid SenderAccountId { get; private set; }
    public string BeneficiaryIban { get; private set; } = string.Empty;
    public string RailName { get; private set; } = string.Empty;
    public long AmountMinorUnits { get; private set; }
    public string Currency { get; private set; } = string.Empty;

    public ExternalTransferStatus Status { get; private set; }
    public string? RailReferenceId { get; private set; }
    public string? FailureReason { get; private set; }

    public int InquiryAttempts { get; private set; }
    public DateTimeOffset? NextInquiryAtUtc { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    private ExternalTransfer() { } // For EF Core

    public ExternalTransfer(
        Guid transferId,
        string endToEndId,
        Guid senderAccountId,
        string beneficiaryIban,
        string railName,
        long amountMinorUnits,
        string currency)
    {
        if (amountMinorUnits <= 0)
            throw new DomainException("INVALID_AMOUNT", "External transfer amount must be positive.");

        TransferId = transferId;
        EndToEndId = endToEndId;
        SenderAccountId = senderAccountId;
        BeneficiaryIban = beneficiaryIban.Trim().ToUpperInvariant();
        RailName = railName.Trim().ToUpperInvariant();
        AmountMinorUnits = amountMinorUnits;
        Currency = currency.Trim().ToUpperInvariant();
        Status = ExternalTransferStatus.Created;
        CreatedAtUtc = DateTimeOffset.UtcNow;
        UpdatedAtUtc = CreatedAtUtc;
    }

    public void MarkFundsReserved()
    {
        if (Status != ExternalTransferStatus.Created)
            throw new DomainException("INVALID_TRANSITION", $"Cannot reserve funds from state {Status}.");

        Status = ExternalTransferStatus.FundsReserved;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void MarkSubmitted()
    {
        // Idempotent if outbox worker retries after a crash
        if (Status is ExternalTransferStatus.Submitted or ExternalTransferStatus.Accepted
            or ExternalTransferStatus.Settled or ExternalTransferStatus.Completed or ExternalTransferStatus.Reversed)
            return;

        if (Status != ExternalTransferStatus.FundsReserved)
            throw new DomainException("INVALID_TRANSITION", $"Cannot submit transfer from state {Status}.");

        Status = ExternalTransferStatus.Submitted;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Handles synchronous ACCEPTED ack from the rail.
    /// Safely no-ops if an asynchronous SETTLED webhook already arrived out-of-order.
    /// </summary>
    public void ApplyAccepted(string railReferenceId)
    {
        if (Status is ExternalTransferStatus.Accepted or ExternalTransferStatus.Settled
            or ExternalTransferStatus.Completed or ExternalTransferStatus.Reversed)
            return;

        if (Status is not (ExternalTransferStatus.FundsReserved or ExternalTransferStatus.Submitted or ExternalTransferStatus.Unknown))
            throw new DomainException("INVALID_TRANSITION", $"Cannot accept transfer in state {Status}.");

        RailReferenceId = railReferenceId;
        Status = ExternalTransferStatus.Accepted;
        NextInquiryAtUtc = null;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Transitions transfer to UNKNOWN on rail socket timeout and schedules
    /// capped exponential backoff + jitter to avoid 429 status-inquiry storms.
    /// </summary>
    public void MarkUnknown(int jitterSeconds)
    {
        if (Status is ExternalTransferStatus.Settled or ExternalTransferStatus.Completed or ExternalTransferStatus.Reversed)
            return;

        Status = ExternalTransferStatus.Unknown;
        InquiryAttempts++;

        // Capped exponential backoff: 5s, 15s, 45s, 135s... capped at 600s + random jitter
        var baseDelaySeconds = Math.Min(600, (int)(5 * Math.Pow(3, Math.Min(InquiryAttempts - 1, 5))));
        NextInquiryAtUtc = DateTimeOffset.UtcNow.AddSeconds(baseDelaySeconds + Math.Clamp(jitterSeconds, 0, 10));
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Monotonic transition: allows direct jump from FundsReserved/Submitted/Unknown -> Settled
    /// when a webhook arrives before the synchronous HTTP response finishes committing.
    /// </summary>
    public bool ApplySettled(string? railReferenceId = null)
    {
        if (Status is ExternalTransferStatus.Settled or ExternalTransferStatus.Completed)
            return false; // Already settled; idempotent no-op

        if (Status == ExternalTransferStatus.Reversed)
            throw new DomainException("SETTLED_AFTER_REVERSAL",
                $"Transfer {TransferId} settled after reversal; escalate to Reconciliation Suspense.");

        if (!string.IsNullOrWhiteSpace(railReferenceId))
            RailReferenceId = railReferenceId;

        Status = ExternalTransferStatus.Settled;
        NextInquiryAtUtc = null;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
        return true;
    }

    public void MarkCompleted()
    {
        if (Status == ExternalTransferStatus.Completed)
            return;

        if (Status != ExternalTransferStatus.Settled)
            throw new DomainException("INVALID_TRANSITION", $"Cannot complete transfer from state {Status}.");

        Status = ExternalTransferStatus.Completed;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public bool ApplyRejectedAndReverse(string reason)
    {
        if (Status == ExternalTransferStatus.Reversed)
            return false; // Already reversed

        if (Status is ExternalTransferStatus.Settled or ExternalTransferStatus.Completed)
            throw new DomainException("REJECTED_AFTER_SETTLEMENT",
                $"Cannot reverse already settled transfer {TransferId}.");

        FailureReason = reason;
        Status = ExternalTransferStatus.Reversed;
        NextInquiryAtUtc = null;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
        return true;
    }
}
