using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

public enum EntryDirection { DEBIT, CREDIT }

public sealed class JournalTransaction : IImmutableEntity
{
    public Guid TransactionId { get; private set; }
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string ReferenceType { get; private set; } = string.Empty;
    public Guid? ReversedTransactionId { get; private set; }
    public string Narrative { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }

    private readonly List<LedgerEntry> _entries = new();
    public IReadOnlyCollection<LedgerEntry> Entries => _entries.AsReadOnly();

    private JournalTransaction() { }

    public static JournalTransaction CreateBalanced(
        string idempotencyKey,
        string referenceType,
        string narrative,
        IEnumerable<(Guid AccountId, EntryDirection Direction, long Amount, string Currency)> lines,
        Guid? reversedTransactionId = null)
    {
        var txId = Guid.NewGuid();
        var tx = new JournalTransaction
        {
            TransactionId = txId,
            IdempotencyKey = idempotencyKey,
            ReferenceType = referenceType,
            ReversedTransactionId = reversedTransactionId,
            Narrative = narrative,
            CreatedAt = DateTimeOffset.UtcNow
        };

        long debits = 0;
        long credits = 0;
        string? currency = null;

        foreach (var line in lines)
        {
            if (line.Amount <= 0)
                throw new DomainException("INVALID_ENTRY_AMOUNT", "Ledger entry amount must be > 0.");

            currency ??= line.Currency.ToUpperInvariant();
            if (!string.Equals(currency, line.Currency, StringComparison.OrdinalIgnoreCase))
                throw new DomainException("MIXED_CURRENCY_JOURNAL", "All lines in a journal must share currency.");

            if (line.Direction == EntryDirection.DEBIT) debits += line.Amount;
            else credits += line.Amount;

            tx._entries.Add(new LedgerEntry(Guid.NewGuid(), txId, line.AccountId, line.Direction, line.Amount, currency));
        }

        if (tx._entries.Count < 2 || debits != credits)
            throw new DomainException("UNBALANCED_JOURNAL", $"Debits ({debits}) must equal Credits ({credits}).");

        return tx;
    }
}

public sealed class LedgerEntry : IImmutableEntity
{
    public Guid EntryId { get; set; }
    public Guid Id { get => EntryId; set => EntryId = value; }
    public Guid TransactionId { get; set; }
    public Guid AccountId { get; set; }
    public EntryDirection Direction { get; set; }
    public long Amount { get; set; }
    public string Currency { get; set; } = string.Empty;
    public DateOnly ValueDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public LedgerEntry()
    {
        EntryId = Guid.NewGuid();
        ValueDate = DateOnly.FromDateTime(DateTime.UtcNow);
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public LedgerEntry(Guid entryId, Guid transactionId, Guid accountId, EntryDirection direction, long amount, string currency)
    {
        EntryId = entryId;
        TransactionId = transactionId;
        AccountId = accountId;
        Direction = direction;
        Amount = amount;
        Currency = currency.ToUpperInvariant();
        ValueDate = DateOnly.FromDateTime(DateTime.UtcNow);
        CreatedAt = DateTimeOffset.UtcNow;
    }
}

public sealed class IdempotencyRecord
{
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string RequestHash { get; private set; } = string.Empty;
    public string Status { get; private set; } = string.Empty;
    public int? ResponseCode { get; private set; }
    public string? ResponseBody { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public IdempotencyRecord() { }

    public IdempotencyRecord(string idempotencyKey, string requestHash, string status = "IN_PROGRESS", int? responseCode = null, string? responseBody = null)
    {
        IdempotencyKey = idempotencyKey;
        RequestHash = requestHash;
        Status = status;
        ResponseCode = responseCode;
        ResponseBody = responseBody;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public void Complete(int responseCode, string responseBody)
    {
        Status = "COMPLETED";
        ResponseCode = responseCode;
        ResponseBody = responseBody;
    }
}
