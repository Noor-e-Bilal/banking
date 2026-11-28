using Banking.Domain.Common;

namespace Banking.Domain.Entities;

public class JournalTransaction : IImmutableEntity
{
    public Guid Id { get; set; }
    public string IdempotencyKey { get; set; } = string.Empty;
    public string ReferenceType { get; set; } = string.Empty; // INTERNAL_TRANSFER, EXTERNAL_RESERVE, EXTERNAL_SETTLE, REVERSAL
    public Guid? ReversedTransactionId { get; set; }
    public string Narrative { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public ICollection<LedgerEntry> Entries { get; set; } = new List<LedgerEntry>();
}

public class LedgerEntry : IImmutableEntity
{
    public Guid Id { get; set; }
    public Guid TransactionId { get; set; }
    public Guid AccountId { get; set; }
    public string Direction { get; set; } = string.Empty; // DEBIT or CREDIT
    public long Amount { get; set; }
    public string Currency { get; set; } = "PKR";
    public DateOnly ValueDate { get; set; } = DateOnly.FromDateTime(DateTime.UtcNow);
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
