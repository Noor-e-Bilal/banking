using Banking.Domain.Common;

namespace Banking.Domain.Entities;

public enum ExternalTransferState
{
    Created = 1,
    FundsReserved = 2,
    Submitted = 3,
    Unknown = 4,
    Settled = 5,
    Completed = 6,
    Rejected = 7,
    Reversed = 8
}

public class ExternalTransfer
{
    public Guid TransferId { get; set; }
    public string EndToEndId { get; set; } = string.Empty;
    public string IdempotencyKey { get; set; } = string.Empty;
    public Guid SenderAccountId { get; set; }
    public string BeneficiaryIban { get; set; } = string.Empty;
    public long Amount { get; set; }
    public string Currency { get; set; } = "PKR";
    public ExternalTransferState State { get; set; } = ExternalTransferState.Created;
    public int InquiryAttempts { get; set; }
    public DateTimeOffset? NextInquiryAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public bool CanTransitionTo(ExternalTransferState next)
    {
        if (State is ExternalTransferState.Completed or ExternalTransferState.Reversed)
            return false; // Terminal states are locked forever

        return (State, next) switch
        {
            (ExternalTransferState.Created, ExternalTransferState.FundsReserved) => true,
            (ExternalTransferState.FundsReserved, ExternalTransferState.Submitted) => true,
            (ExternalTransferState.FundsReserved, ExternalTransferState.Settled) => true, // Out-of-order webhook
            (ExternalTransferState.Submitted, ExternalTransferState.Settled) => true,
            (ExternalTransferState.Submitted, ExternalTransferState.Rejected) => true,
            (ExternalTransferState.Submitted, ExternalTransferState.Unknown) => true,
            (ExternalTransferState.Unknown, ExternalTransferState.Settled) => true,
            (ExternalTransferState.Unknown, ExternalTransferState.Rejected) => true,
            (ExternalTransferState.Settled, ExternalTransferState.Completed) => true,
            (ExternalTransferState.Rejected, ExternalTransferState.Reversed) => true,
            _ => false
        };
    }
}

public class OutboxEvent : IImmutableEntity
{
    public Guid Id { get; set; }
    public string AggregateType { get; set; } = "ExternalTransfer";
    public Guid AggregateId { get; set; }
    public string EventType { get; set; } = "SUBMIT_TO_RAIL";
    public string PayloadJson { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class OutboxDispatchStatus
{
    public Guid OutboxEventId { get; set; }
    public string Status { get; set; } = "PENDING"; // PENDING, DISPATCHED
    public int Attempts { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
}

public class RailInboxEvent : IImmutableEntity
{
    public Guid Id { get; set; }
    public string RailName { get; set; } = "RAAST_SIM";
    public string ExternalEventId { get; set; } = string.Empty; // Unique per rail callback
    public string EndToEndId { get; set; } = string.Empty;
    public string EventType { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class ReconciliationBreak
{
    public Guid BreakId { get; set; }
    public string EndToEndId { get; set; } = string.Empty;
    public string BreakType { get; set; } = string.Empty; // MISSING_INTERNAL, MISSING_RAIL, AMOUNT_MISMATCH
    public long DiscrepancyAmount { get; set; }
    public string Status { get; set; } = "OPEN"; // OPEN, RESOLVED
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
