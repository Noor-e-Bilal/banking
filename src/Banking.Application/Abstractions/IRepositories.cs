using Banking.Domain.Common;
using Banking.Domain.Entities;

namespace Banking.Application.Abstractions;

public interface IImmutableRepository<T> where T : class, IImmutableEntity
{
    Task AddAsync(T entity, CancellationToken ct = default);
    Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default);
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
}

public interface IRepository<T> where T : class
{
    Task AddAsync(T entity, CancellationToken ct = default);
    void Update(T entity);
}

public interface IAccountRepository : IRepository<Account>
{
    Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(IEnumerable<Guid> accountIds, CancellationToken ct = default);
    Task<Account?> GetByIdAsync(Guid accountId, CancellationToken ct = default);
}

public interface IUnitOfWork : IAsyncDisposable
{
    IAccountRepository Accounts { get; }
    IImmutableRepository<JournalTransaction> Journals { get; }
    IImmutableRepository<LedgerEntry> LedgerEntries { get; }
    IImmutableRepository<OutboxEvent> OutboxEvents { get; }
    IImmutableRepository<RailInboxEvent> RailInbox { get; }
    IRepository<IdempotencyRecord> IdempotencyRecords { get; }
    IRepository<ExternalTransfer> ExternalTransfers { get; }
    IRepository<OutboxDispatchStatus> OutboxStatuses { get; }
    IRepository<ReconciliationBreak> ReconciliationBreaks { get; }
    IRepository<UserDevice> Devices { get; }
    IRepository<RefreshTokenFamily> TokenFamilies { get; }
    IRepository<RefreshTokenRecord> RefreshTokens { get; }
    IRepository<StepUpChallenge> StepUpChallenges { get; }

    Task BeginTransactionAsync(CancellationToken ct = default);
    Task<int> SaveChangesAsync(CancellationToken ct = default);
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}
