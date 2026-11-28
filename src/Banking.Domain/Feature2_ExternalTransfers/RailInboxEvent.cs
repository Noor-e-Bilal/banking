using Banking.Domain.Common;

namespace Banking.Domain.Feature2_ExternalTransfers;

/// <summary>
/// Consumer deduplication record enforcing at-most-once side effects
/// when external rails deliver duplicate webhooks.
/// </summary>
public sealed class RailInboxEvent : IImmutableEntity
{
    public Guid InboxId { get; private set; }
    public string RailName { get; private set; } = string.Empty;
    public string ExternalEventId { get; private set; } = string.Empty;
    public string EventType { get; private set; } = string.Empty;
    public DateTimeOffset ProcessedAtUtc { get; private set; }

    private RailInboxEvent() { } // For EF Core

    public RailInboxEvent(string railName, string externalEventId, string eventType)
    {
        InboxId = Guid.NewGuid();
        RailName = railName.Trim().ToUpperInvariant();
        ExternalEventId = externalEventId.Trim();
        EventType = eventType;
        ProcessedAtUtc = DateTimeOffset.UtcNow;
    }
}
