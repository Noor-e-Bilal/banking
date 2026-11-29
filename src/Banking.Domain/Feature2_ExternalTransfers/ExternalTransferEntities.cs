using Banking.Domain.Common;

namespace Banking.Domain.Feature2_ExternalTransfers;

public enum ExternalTransferState
{
    FUNDS_RESERVED = 1,
    SUBMITTED = 2,
    ACCEPTED = 3,
    UNKNOWN = 4,
    SETTLED = 5,
    COMPLETED = 6,
    REJECTED = 7,
    REVERSED = 8,

    // Aliases for compatibility
    FundsReserved = 1,
    Submitted = 2,
    Accepted = 3,
    Unknown = 4,
    Settled = 5,
    Completed = 6,
    Rejected = 7,
    Reversed = 8
}

public sealed class ExternalTransfer
{
    public Guid TransferId { get; set; }
    public string EndToEndId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public Guid SenderAccountId { get; set; }
    public Guid TransitAccountId { get; set; }
    public Guid SettlementAccountId { get; set; }
    public string BeneficiaryIban { get; set; } = string.Empty;
    public string RailName { get; set; } = string.Empty;
    public long AmountMinorUnits { get; set; }
    public long FeeMinorUnits { get; set; }
    public string Currency { get; set; } = string.Empty;
    public ExternalTransferState State { get; set; }
    public int InquiryAttempts { get; set; }
    public DateTimeOffset? NextInquiryAt { get; set; }
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public ExternalTransfer()
    {
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public ExternalTransfer(
        Guid transferId, string endToEndId, string idempotencyKey, Guid senderAccountId,
        string beneficiaryIban, string railName, long amountMinorUnits, long feeMinorUnits, string currency)
    {
        TransferId = transferId;
        EndToEndId = endToEndId;
        IdempotencyKey = idempotencyKey;
        SenderAccountId = senderAccountId;
        BeneficiaryIban = beneficiaryIban;
        RailName = railName;
        AmountMinorUnits = amountMinorUnits;
        FeeMinorUnits = feeMinorUnits;
        Currency = currency.ToUpperInvariant();
        State = ExternalTransferState.FUNDS_RESERVED;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public bool IsTerminal => State is ExternalTransferState.COMPLETED or ExternalTransferState.REVERSED;

    public bool CanTransitionTo(ExternalTransferState targetState)
    {
        if (IsTerminal) return false;
        if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
        {
            if (targetState is ExternalTransferState.SUBMITTED or ExternalTransferState.FUNDS_RESERVED or ExternalTransferState.UNKNOWN or ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
                return false;
        }
        if (State is ExternalTransferState.REJECTED && targetState is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED or ExternalTransferState.ACCEPTED)
            return false;
        return true;
    }

    public void MarkSubmitted()
    {
        if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;
        State = ExternalTransferState.SUBMITTED;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public bool TryMarkAccepted()
    {
        // Out-of-order protection: if SETTLED or terminal already arrived, ignore late ACCEPTED
        if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED)
            return false;

        State = ExternalTransferState.ACCEPTED;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public void MarkUnknownWithBackoff(DateTimeOffset now, int jitterSeconds)
    {
        if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;

        State = ExternalTransferState.UNKNOWN;
        InquiryAttempts++;
        // Exponential backoff: 5s, 15s, 45s, 135s... capped at 600s + jitter
        var delaySeconds = Math.Min(600, 5 * (int)Math.Pow(3, Math.Min(InquiryAttempts - 1, 5))) + jitterSeconds;
        NextInquiryAt = now.AddSeconds(delaySeconds);
        UpdatedAt = now;
    }

    public bool TryTransitionToSettled()
    {
        if (State == ExternalTransferState.COMPLETED || State == ExternalTransferState.SETTLED)
            return false;
        if (State == ExternalTransferState.REVERSED || State == ExternalTransferState.REJECTED)
            throw new DomainException("CONFLICTING_SETTLEMENT", $"Cannot settle transfer {EndToEndId} already in {State}.");

        // Monotonic jump allowed directly from FUNDS_RESERVED, SUBMITTED, ACCEPTED, or UNKNOWN
        State = ExternalTransferState.SETTLED;
        NextInquiryAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public void MarkCompleted()
    {
        if (State != ExternalTransferState.SETTLED)
            throw new DomainException("INVALID_STATE", "Transfer must be SETTLED before COMPLETED.");
        State = ExternalTransferState.COMPLETED;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public bool TryTransitionToRejected(string reason)
    {
        if (State is ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
            return false;
        if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
            throw new DomainException("CONFLICTING_REJECTION", $"Cannot reject transfer {EndToEndId} already in {State}.");

        State = ExternalTransferState.REJECTED;
        FailureReason = reason;
        NextInquiryAt = null;
        UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    public void MarkReversed()
    {
        if (State != ExternalTransferState.REJECTED)
            throw new DomainException("INVALID_STATE", "Transfer must be REJECTED before REVERSED.");
        State = ExternalTransferState.REVERSED;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

public sealed class OutboxEvent : IImmutableEntity
{
    public Guid OutboxId { get; private set; }
    public string AggregateType { get; private set; } = string.Empty;
    public Guid AggregateId { get; private set; }
    public string EventType { get; private set; } = string.Empty;
    public string PayloadJson { get; private set; } = string.Empty;
    public string Status { get; private set; } = "PENDING";
    public int Attempts { get; private set; }
    public int RetryCount { get => Attempts; set => Attempts = value; }
    public DateTimeOffset NextAttemptAt { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    private OutboxEvent() { }

    public OutboxEvent(Guid outboxId, string aggregateType, Guid aggregateId, string eventType, string payloadJson)
    {
        OutboxId = outboxId;
        AggregateType = aggregateType;
        AggregateId = aggregateId;
        EventType = eventType;
        PayloadJson = payloadJson;
        Status = "PENDING";
        NextAttemptAt = DateTimeOffset.UtcNow;
        CreatedAt = DateTimeOffset.UtcNow;
    }
}

public sealed class RailInboxEvent : IImmutableEntity
{
    public Guid InboxId { get; private set; }
    public string RailName { get; private set; } = string.Empty;
    public string RailEventId { get; private set; } = string.Empty;
    public string EndToEndId { get; private set; } = string.Empty;
    public string PayloadJson { get; private set; } = string.Empty;
    public DateTimeOffset ReceivedAt { get; private set; }

    public RailInboxEvent() { }

    public RailInboxEvent(string railName, string railEventId, string endToEndId, string payloadJson)
    {
        InboxId = Guid.NewGuid();
        RailName = railName;
        RailEventId = railEventId;
        EndToEndId = endToEndId;
        PayloadJson = payloadJson;
        ReceivedAt = DateTimeOffset.UtcNow;
    }
}

public enum BreakType { MISSING_IN_RAIL, MISSING_IN_LEDGER, AMOUNT_MISMATCH }

public sealed class ReconciliationBreak
{
    public Guid BreakId { get; private set; }
    public string RailName { get; private set; } = string.Empty;
    public DateOnly SettlementDate { get; private set; }
    public string EndToEndId { get; private set; } = string.Empty;
    public BreakType BreakType { get; private set; }
    public long ExpectedAmount { get; private set; }
    public long ActualAmount { get; private set; }
    public string Status { get; private set; } = "OPEN";
    public DateTimeOffset CreatedAt { get; private set; }

    private ReconciliationBreak() { }

    public ReconciliationBreak(
        Guid breakId, string railName, DateOnly settlementDate, string endToEndId,
        BreakType breakType, long expectedAmount, long actualAmount)
    {
        BreakId = breakId;
        RailName = railName;
        SettlementDate = settlementDate;
        EndToEndId = endToEndId;
        BreakType = breakType;
        ExpectedAmount = expectedAmount;
        ActualAmount = actualAmount;
        Status = "OPEN";
        CreatedAt = DateTimeOffset.UtcNow;
    }
}
