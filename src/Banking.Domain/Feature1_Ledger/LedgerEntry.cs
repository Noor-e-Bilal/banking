using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

/// <summary>
/// Single immutable debit or credit posting inside the General Ledger.
/// Mistakes are never edited; they are corrected via a new reversing JournalTransaction.
/// </summary>
public sealed class LedgerEntry : IImmutableEntity
{
    public Guid EntryId { get; private set; }
    public Guid TransactionId { get; private set; }
    public Guid AccountId { get; private set; }
    public EntryDirection Direction { get; private set; }
    public long Amount { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public DateOnly ValueDate { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }

    private LedgerEntry() { } // For EF Core

    internal LedgerEntry(
        Guid entryId,
        Guid transactionId,
        Guid accountId,
        EntryDirection direction,
        long amount,
        string currency,
        DateTimeOffset createdAtUtc)
    {
        EntryId = entryId;
        TransactionId = transactionId;
        AccountId = accountId;
        Direction = direction;
        Amount = amount;
        Currency = currency;
        ValueDate = DateOnly.FromDateTime(createdAtUtc.UtcDateTime);
        CreatedAtUtc = createdAtUtc;
    }
}
