# Feature 1: Double-Entry Ledger & Atomic Idempotent Internal Transfer
## Cellular-Level Architecture, Line-by-Line Code & Incident Deep Dive

---

## 1. End-to-End Execution Timeline (Millisecond by Millisecond)

Suppose **Alice** (`aaaaaaaa-...`) sends **5,000.00 PKR** (`500,000` paisa) to **Bob** (`bbbbbbbb-...`) with a **50.00 PKR** (`5,000` paisa) transfer fee going to **Fee_Income** (`11111111-...`).

```text
t = 0ms   [Client] User opens Confirm Modal -> generates UUID v4 Idempotency-Key ("idem-9f8a...") ONCE.
t = 2ms   [API]    POST /api/v1/transfers/internal arrives with header Idempotency-Key: idem-9f8a...
t = 3ms   [App]    Computes SHA-256 request fingerprint:
                   SHA256("senderId|receiverId|feeId|500000|5000|PKR")
t = 4ms   [DB]     BEGIN TRANSACTION (PostgreSQL ReadCommitted)
t = 5ms   [DB]     INSERT INTO idempotency_keys ... ON CONFLICT (idempotency_key) DO NOTHING
                   -> Returns 1 row inserted (this worker owns execution).
t = 7ms   [App]    Collects ALL participating accounts: [Alice, Bob, Fee_Income].
                   Deduplicates & sorts ascending by UUID: [11111111..., aaaaaaaa..., bbbbbbbb...]
t = 8ms   [DB]     SELECT * FROM accounts WHERE account_id = ANY(...) ORDER BY account_id ASC FOR UPDATE
                   -> PostgreSQL acquires row-level exclusive locks in global ascending order.
t = 10ms  [Domain] Checks Alice's AvailableBalance:
                   Available = LedgerBalance (10,000,000) - PendingHolds (0) + OverdraftLimit (500,000)
                             = 10,500,000 >= 505,000 (500,000 amount + 5,000 fee) -> PASS.
t = 11ms  [Domain] JournalTransaction.CreateBalanced(...) builds 3 immutable LedgerEntry lines:
                   Line 1: DEBIT  Alice       505,000 PKR
                   Line 2: CREDIT Bob         500,000 PKR
                   Line 3: CREDIT Fee_Income    5,000 PKR
                   Asserts SUM(DEBIT) [505,000] == SUM(CREDIT) [505,000] -> PASS.
t = 12ms  [DB]     EF Core SaveChangesAsync():
                   - Runs EnforceImmutabilityGuard() (verifies no IImmutableEntity is Modified/Deleted).
                   - INSERTs 1 row into journal_transactions + 3 rows into ledger_entries.
                   - UPDATEs materialized ledger_balance & increments version on Alice, Bob, Fee_Income.
                   - UPDATEs idempotency_keys SET status = 'COMPLETED', response_code = 200, response_body = ...
t = 15ms  [DB]     COMMIT -> Releases all 3 row locks simultaneously; changes become durable.
t = 16ms  [Client] Receives 200 OK { transactionId, status: "COMPLETED", senderAvailableBalance: 9995000 }.
```

---

## 2. Line-by-Line Code Walkthrough (Every Layer)

### Layer 1: PostgreSQL Schema & Engine-Level Constraints (`BankDbContext.cs` + `DatabaseSeeder.cs`)
Why we don't rely solely on C# `if` statements: even if a developer runs raw SQL or bypasses domain services, PostgreSQL itself enforces financial invariants.

```csharp
// BankDbContext.OnModelCreating (accounts table)
b.Entity<Account>(e =>
{
    e.ToTable("accounts", t =>
    {
        // 1. Overdraft limit can never be negative
        t.HasCheckConstraint("chk_overdraft_non_negative", "overdraft_limit >= 0");
        // 2. Available balance can NEVER drop below zero even under direct SQL updates
        t.HasCheckConstraint("chk_available_balance_non_negative",
            "(ledger_balance - pending_holds + overdraft_limit) >= 0");
    });
    e.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken(); // Optimistic backup token
    e.Ignore(x => x.AvailableBalance); // Computed in domain: LedgerBalance - PendingHolds + OverdraftLimit
});
```

And inside `DatabaseSeeder.cs`, PostgreSQL blocks `UPDATE` or `DELETE` on `ledger_entries` at the storage trigger level:
```sql
CREATE OR REPLACE FUNCTION prevent_ledger_mutation() RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION 'ledger_entries is append-only; UPDATE and DELETE are forbidden';
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_immutable_ledger_entries ON ledger_entries;
CREATE TRIGGER trg_immutable_ledger_entries
BEFORE UPDATE OR DELETE ON ledger_entries
FOR EACH ROW EXECUTE FUNCTION prevent_ledger_mutation();
```

---

### Layer 2: Domain Invariants (`Account.cs` & `JournalAndLedger.cs`)

#### `Account.cs` — Why `AvailableBalance` != `LedgerBalance`
```csharp
public long LedgerBalance { get; private set; }   // Sum of officially posted entries
public long PendingHolds { get; private set; }    // Reserved funds (e.g., pending card auths)
public long OverdraftLimit { get; private set; }  // Approved credit buffer

// The ONLY balance checked before any debit:
public long AvailableBalance => LedgerBalance - PendingHolds + OverdraftLimit;

public void EnsureCanDebit(long amountMinorUnits)
{
    if (Status != AccountStatus.ACTIVE)
        throw new DomainException("ACCOUNT_INACTIVE", $"Account {AccountId} is {Status}.");
    if (amountMinorUnits <= 0)
        throw new DomainException("INVALID_DEBIT", "Debit amount must be positive.");
    if (AvailableBalance < amountMinorUnits)
        throw new DomainException("INSUFFICIENT_FUNDS",
            $"Available balance {AvailableBalance} is less than required {amountMinorUnits}.");
}
```
* **Why `long` minor units?** `500.00 PKR` is stored as `50000` paisa. Binary floating-point types (`float`/`double`) cannot represent `0.1` or `0.2` cleanly in base-2 (`0.1 + 0.2 = 0.30000000000000004`), causing silent penny drift over millions of ledger lines. `long` integer arithmetic is 100% exact.

#### `JournalTransaction.cs` & `LedgerEntry.cs` — Compile-Time & Domain Double-Entry Guard
```csharp
public sealed class LedgerEntry : IImmutableEntity // Marker interface blocking Update/Delete
{
    public Guid EntryId { get; private set; }
    public Guid TransactionId { get; private set; }
    public Guid AccountId { get; private set; }
    public EntryDirection Direction { get; private set; } // DEBIT or CREDIT
    public long Amount { get; private set; }
    public string Currency { get; private set; }
    // Notice: private setters + no Update() methods exist anywhere on this class.
}

public static JournalTransaction CreateBalanced(
    string idempotencyKey,
    string referenceType,
    string narrative,
    IEnumerable<(Guid AccountId, EntryDirection Direction, long Amount, string Currency)> lines)
{
    var lineList = lines.ToList();
    if (lineList.Count < 2)
        throw new DomainException("UNBALANCED_JOURNAL", "Double-entry journal requires at least 2 lines.");

    // Group by currency so multi-currency entries cannot mask an imbalance
    foreach (var group in lineList.GroupBy(l => l.Currency.ToUpperInvariant()))
    {
        long totalDebits = group.Where(x => x.Direction == EntryDirection.DEBIT).Sum(x => x.Amount);
        long totalCredits = group.Where(x => x.Direction == EntryDirection.CREDIT).Sum(x => x.Amount);

        if (totalDebits != totalCredits)
            throw new DomainException("UNBALANCED_JOURNAL",
                $"Currency {group.Key}: Debits ({totalDebits}) != Credits ({totalCredits}).");
    }
    // ... constructs immutable JournalTransaction + LedgerEntry children
}
```

---

### Layer 3: EF Core Immutability Guard (`BankDbContext.cs` & `BaseRepositories.cs`)
Even if a future developer injects `BankDbContext` directly, `SaveChangesAsync` inspects the EF Core `ChangeTracker` before generating SQL:

```csharp
private void EnforceImmutabilityGuard()
{
    var illegal = ChangeTracker.Entries<IImmutableEntity>()
        .Where(e => e.State is EntityState.Modified or EntityState.Deleted)
        .ToList();

    if (illegal.Count > 0)
    {
        var names = string.Join(", ", illegal.Select(e => e.Entity.GetType().Name).Distinct());
        throw new DomainException("IMMUTABILITY_VIOLATION",
            $"Append-only entity mutation blocked by DbContext guard: {names}");
    }
}
```
And at compile time, `IImmutableRepository<T> where T : class, IImmutableEntity` literally does not have `Update(T)` or `Remove(T)` methods on its interface.

---

### Layer 4: Application Orchestration (`InternalTransferService.cs` — Line by Line)

```csharp
// Lines 35-36: Deterministic SHA-256 fingerprint of the financial intent
var requestHash = HashingHelper.ComputeSha256(
    $"{req.SenderAccountId}|{req.ReceiverAccountId}|{req.FeeAccountId}|{req.AmountMinorUnits}|{req.FeeMinorUnits}|{req.Currency.ToUpperInvariant()}");

await uow.BeginTransactionAsync(ct);
try
{
    // Lines 41-52: Atomic Idempotency Gate
    var claimed = await uow.IdempotencyKeys.TryClaimAsync(req.IdempotencyKey, requestHash, ct);
    if (!claimed)
    {
        // Another worker already inserted this key. Lock the row (FOR UPDATE) so if Worker 1 is still
        // mid-transaction, Worker 2 cleanly waits until Worker 1 commits!
        var existing = await uow.IdempotencyKeys.GetLockedAsync(req.IdempotencyKey, ct)
            ?? throw new DomainException("IDEMPOTENCY_CONFLICT", "Unable to retrieve idempotency record.");

        // Security check: reject if client reused the same UUID with a tampered amount/receiver
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            throw new DomainException("IDEMPOTENCY_PAYLOAD_MISMATCH", "Idempotency-Key reused with different payload.");

        await uow.CommitAsync(ct);
        return JsonSerializer.Deserialize<InternalTransferResponse>(existing.ResponseBody!)!;
    }

    // Lines 55-59: Collect ALL accounts (including FeeAccountId) and lock in ascending UUID order
    var idsToLock = req.FeeMinorUnits > 0
