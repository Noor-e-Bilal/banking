using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

/// <summary>
/// Immutable header grouping balanced double-entry LedgerEntry lines.
/// Guarantees SUM(DEBIT) == SUM(CREDIT) at construction time.
/// </summary>
public sealed class JournalTransaction : IImmutableEntity
{
    private readonly List<LedgerEntry> _entries = [];

    public Guid TransactionId { get; private set; }
    public string IdempotencyKey { get; private set; } = string.Empty;
    public string ReferenceType { get; private set; } = string.Empty;
    public Guid? ReversedTransactionId { get; private set; }
    public string Narrative { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }

    public IReadOnlyCollection<LedgerEntry> Entries => _entries.AsReadOnly();

    private JournalTransaction() { } // For EF Core

    public static JournalTransaction CreateBalanced(
        string idempotencyKey,
        string referenceType,
        string narrative,
        IEnumerable<(Guid AccountId, EntryDirection Direction, Money Amount)> lines,
        Guid? reversedTransactionId = null)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new DomainException("MISSING_IDEMPOTENCY_KEY", "Idempotency key is required.");

        var lineList = lines.ToList();
        if (lineList.Count < 2)
            throw new DomainException("UNBALANCED_JOURNAL", "A double-entry journal requires at least two lines.");

        var txId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var tx = new JournalTransaction
        {
            TransactionId = txId,
            IdempotencyKey = idempotencyKey.Trim(),
            ReferenceType = referenceType,
            ReversedTransactionId = reversedTransactionId,
            Narrative = narrative,
            CreatedAtUtc = now
        };

        // Verify per-currency double-entry invariant: Total Debits == Total Credits
        var totalsByCurrency = new Dictionary<string, (long Debits, long Credits)>(StringComparer.Ordinal);

        foreach (var (accountId, direction, money) in lineList)
        {
            if (money.MinorUnits <= 0)
                throw new DomainException("INVALID_ENTRY_AMOUNT", "Ledger entry amount must be strictly positive.");

            totalsByCurrency.TryGetValue(money.Currency, out var current);
            totalsByCurrency[money.Currency] = direction == EntryDirection.Debit
                ? (checked(current.Debits + money.MinorUnits), current.Credits)
                : (current.Debits, checked(current.Credits + money.MinorUnits));

            tx._entries.Add(new LedgerEntry(Guid.NewGuid(), txId, accountId, direction, money.MinorUnits, money.Currency, now));
        }

        foreach (var (currency, (debits, credits)) in totalsByCurrency)
        {
            if (debits != credits)
                throw new DomainException("UNBALANCED_JOURNAL",
                    $"Journal out of balance for {currency}: Debits ({debits}) != Credits ({credits}).");
        }

        return tx;
    }
}
