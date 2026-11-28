using Banking.Domain.Common.Repositories;

namespace Banking.Domain.Feature1_Ledger;

public interface IAccountRepository : IRepository<Account>
{
    /// <summary>
    /// Acquires PostgreSQL FOR UPDATE row locks on all participating accounts
    /// in strict ascending AccountId order (ORDER BY account_id ASC FOR UPDATE)
    /// to prevent AB-BA and fee-sweep deadlocks (SQLSTATE 40P01).
    /// </summary>
    Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(
        IEnumerable<Guid> accountIds,
        CancellationToken ct = default);
}
