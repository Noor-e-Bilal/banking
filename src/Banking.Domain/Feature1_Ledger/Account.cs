using Banking.Domain.Common;

namespace Banking.Domain.Feature1_Ledger;

/// <summary>
/// Materialized running-balance account updated inside the exact same ACID transaction
/// as append-only LedgerEntry postings. Enforces AvailableBalance >= 0 invariant.
/// </summary>
public sealed class Account
{
    public Guid AccountId { get; private set; }
    public Guid OwnerId { get; private set; }
    public AccountType AccountType { get; private set; }
    public string Currency { get; private set; } = string.Empty;

    /// <summary>Sum of posted ledger entries in minor units.</summary>
    public long LedgerBalance { get; private set; }

    /// <summary>Active authorizations/holds reducing spendable funds.</summary>
    public long PendingHolds { get; private set; }

    /// <summary>Approved credit buffer allowing negative ledger balance up to this cap.</summary>
    public long OverdraftLimit { get; private set; }

    public AccountStatus Status { get; private set; }
    public long Version { get; private set; }
    public DateTimeOffset UpdatedAtUtc { get; private set; }

    /// <summary>Spendable funds: LedgerBalance - PendingHolds + OverdraftLimit.</summary>
    public long AvailableBalance => LedgerBalance - PendingHolds + OverdraftLimit;

    private Account() { } // For EF Core

    public Account(
        Guid accountId,
        Guid ownerId,
        AccountType accountType,
        string currency,
        long initialLedgerBalance = 0,
        long overdraftLimit = 0)
    {
        if (string.IsNullOrWhiteSpace(currency) || currency.Trim().Length != 3)
            throw new DomainException("INVALID_CURRENCY", "Currency must be a 3-letter ISO code.");
        if (overdraftLimit < 0)
            throw new DomainException("INVALID_OVERDRAFT", "Overdraft limit cannot be negative.");
        if (initialLedgerBalance + overdraftLimit < 0)
            throw new DomainException("INSUFFICIENT_FUNDS", "Initial balance breaches overdraft limit.");

        AccountId = accountId;
        OwnerId = ownerId;
        AccountType = accountType;
        Currency = currency.Trim().ToUpperInvariant();
        LedgerBalance = initialLedgerBalance;
        PendingHolds = 0;
        OverdraftLimit = overdraftLimit;
        Status = AccountStatus.Active;
        Version = 1;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void EnsureActiveAndCurrency(string expectedCurrency)
    {
        if (Status != AccountStatus.Active)
            throw new DomainException("ACCOUNT_NOT_ACTIVE", $"Account {AccountId} is {Status}.");

        if (!string.Equals(Currency, expectedCurrency, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("CURRENCY_MISMATCH", $"Account currency {Currency} does not match {expectedCurrency}.");
    }

    /// <summary>
    /// Debits a customer liability account (decreases balance) or credits an asset/income account.
    /// For customer deposits, verifies AvailableBalance covers the outflow.
    /// </summary>
    public void ApplyCustomerOutflow(long amountMinorUnits)
    {
        if (amountMinorUnits <= 0)
            throw new DomainException("INVALID_AMOUNT", "Outflow amount must be positive.");

        if (AvailableBalance < amountMinorUnits)
            throw new DomainException("INSUFFICIENT_FUNDS",
                $"Insufficient available balance on account {AccountId}. Available: {AvailableBalance}, Requested: {amountMinorUnits}.");

        LedgerBalance = checked(LedgerBalance - amountMinorUnits);
        Version++;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Credits a liability or income account (increases balance).
    /// </summary>
    public void ApplyInflow(long amountMinorUnits)
    {
        if (amountMinorUnits <= 0)
            throw new DomainException("INVALID_AMOUNT", "Inflow amount must be positive.");

        LedgerBalance = checked(LedgerBalance + amountMinorUnits);
        Version++;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void PlaceHold(long amountMinorUnits)
    {
        if (amountMinorUnits <= 0)
            throw new DomainException("INVALID_AMOUNT", "Hold amount must be positive.");
        if (AvailableBalance < amountMinorUnits)
            throw new DomainException("INSUFFICIENT_FUNDS", "Insufficient available balance to place hold.");

        PendingHolds = checked(PendingHolds + amountMinorUnits);
        Version++;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }

    public void ReleaseHold(long amountMinorUnits)
    {
        if (amountMinorUnits <= 0 || PendingHolds < amountMinorUnits)
            throw new DomainException("INVALID_HOLD_RELEASE", "Cannot release more than active pending holds.");

        PendingHolds -= amountMinorUnits;
        Version++;
        UpdatedAtUtc = DateTimeOffset.UtcNow;
    }
}
