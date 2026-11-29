using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

public enum AccountType { CUSTOMER_DEPOSIT, FEE_INCOME, TRANSIT, SETTLEMENT, SUSPENSE }
public enum AccountStatus { ACTIVE, FROZEN, CLOSED }

public sealed class Account
{
    public Guid AccountId { get; private set; }
    public Guid OwnerId { get; private set; }
    public AccountType AccountType { get; private set; }
    public string Currency { get; private set; } = string.Empty;
    public long LedgerBalance { get; private set; }
    public long PendingHolds { get; private set; }
    public long OverdraftLimit { get; private set; }
    public AccountStatus Status { get; private set; }
    public long Version { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private Account() { }

    public Account(Guid accountId, Guid ownerId, AccountType type, string currency, long initialBalance = 0, long overdraftLimit = 0)
    {
        AccountId = accountId;
        OwnerId = ownerId;
        AccountType = type;
        Currency = currency.ToUpperInvariant();
        LedgerBalance = initialBalance;
        OverdraftLimit = overdraftLimit;
        Status = AccountStatus.ACTIVE;
        Version = 1;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public long AvailableBalance => LedgerBalance - PendingHolds + OverdraftLimit;

    public void EnsureCanDebit(long amountMinorUnits)
    {
        if (Status != AccountStatus.ACTIVE)
            throw new DomainException("ACCOUNT_INACTIVE", $"Account {AccountId} is {Status}.");
        if (amountMinorUnits <= 0)
            throw new DomainException("INVALID_AMOUNT", "Amount must be positive.");
        if (AvailableBalance < amountMinorUnits)
            throw new DomainException("INSUFFICIENT_FUNDS", $"Available balance {AvailableBalance} is less than {amountMinorUnits}.");
    }

    public void ApplyBalanceDelta(long deltaMinorUnits)
    {
        var nextLedger = LedgerBalance + deltaMinorUnits;
        if (nextLedger - PendingHolds + OverdraftLimit < 0)
            throw new DomainException("INSUFFICIENT_FUNDS", "Resulting available balance cannot be negative.");

        LedgerBalance = nextLedger;
        Version++;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
