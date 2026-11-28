using Banking.Domain.Common;

namespace Banking.Domain.Feature2_ExternalTransfers;

/// <summary>
/// Append-only Transactional Outbox record persisted inside the exact same DB transaction
/// as the customer-to-transit ledger debit, eliminating the dual-write crash gap.
/// </summary>
public sealed class OutboxEvent : IImmutableEntity
{
    public Guid EventId { get; private set; }
    public Guid AggregateId { get; private set; }
    public string EventType { get; private set; } = string.Empty;
    public string PayloadJson { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }

    private OutboxEvent() { } // For EF Core

    public OutboxEvent(Guid aggregateId, string eventType, string payloadJson)
    {
        EventId = Guid.NewGuid();
        AggregateId = aggregateId;
        EventType = eventType;
        PayloadJson = payloadJson;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }
}
