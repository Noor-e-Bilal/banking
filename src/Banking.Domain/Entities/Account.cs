namespace Banking.Domain.Entities;

public class Account
{
    public Guid AccountId { get; set; }
    public Guid OwnerId { get; set; }
    public string AccountType { get; set; } = "CUSTOMER_DEPOSIT"; // CUSTOMER_DEPOSIT, FEE_INCOME, TRANSIT, SUSPENSE, SETTLEMENT
    public string Currency { get; set; } = "PKR";
    public long LedgerBalance { get; set; }
    public long PendingHolds { get; set; }
    public long OverdraftLimit { get; set; }
    public string Status { get; set; } = "ACTIVE";
    public uint RowVersion { get; set; } // PostgreSQL xmin optimistic concurrency token
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public long AvailableBalance => LedgerBalance - PendingHolds + OverdraftLimit;

    public void EnsureCanDebit(long amountMinorUnits)
    {
        if (Status != "ACTIVE")
            throw new InvalidOperationException($"Account {AccountId} is {Status}.");
        if (amountMinorUnits <= 0)
            throw new ArgumentException("Debit amount must be positive.");
        if (AvailableBalance < amountMinorUnits)
            throw new InvalidOperationException("Insufficient available balance.");
    }
}
