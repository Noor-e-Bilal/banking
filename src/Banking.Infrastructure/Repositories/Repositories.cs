using Banking.Application.Abstractions;
using Banking.Domain.Common;
using Banking.Domain.Entities;
using Banking.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Banking.Infrastructure.Repositories;

public class ImmutableRepository<T>(BankDbContext db) : IImmutableRepository<T>
    where T : class, IImmutableEntity
{
    public async Task AddAsync(T entity, CancellationToken ct = default) =>
        await db.Set<T>().AddAsync(entity, ct);

    public async Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) =>
        await db.Set<T>().AddRangeAsync(entities, ct);

    public async Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        await db.Set<T>().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
}

public class Repository<T>(BankDbContext db) : IRepository<T> where T : class
{
    public async Task AddAsync(T entity, CancellationToken ct = default) =>
        await db.Set<T>().AddAsync(entity, ct);

    public void Update(T entity) => db.Set<T>().Update(entity);
}

public sealed class AccountRepository(BankDbContext db) : Repository<Account>(db), IAccountRepository
{
    public async Task<Account?> GetByIdAsync(Guid accountId, CancellationToken ct = default) =>
        await db.Accounts.FirstOrDefaultAsync(a => a.AccountId == accountId, ct);

    public async Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(
        IEnumerable<Guid> accountIds, CancellationToken ct = default)
    {
        var sortedIds = accountIds.Distinct().OrderBy(id => id).ToArray();
        var locked = await db.Accounts
            .FromSqlInterpolated($"SELECT * FROM accounts WHERE "AccountId" = ANY({sortedIds}) ORDER BY "AccountId" ASC FOR UPDATE")
            .ToListAsync(ct);

        if (locked.Count != sortedIds.Length)
            throw new KeyNotFoundException("One or more accounts do not exist.");

        return locked.ToDictionary(a => a.AccountId);
    }
}

public sealed class UnitOfWork(BankDbContext db) : IUnitOfWork
{
    private IDbContextTransaction? _tx;

    public IAccountRepository Accounts { get; } = new AccountRepository(db);
    public IImmutableRepository<JournalTransaction> Journals { get; } = new ImmutableRepository<JournalTransaction>(db);
    public IImmutableRepository<LedgerEntry> LedgerEntries { get; } = new ImmutableRepository<LedgerEntry>(db);
    public IImmutableRepository<OutboxEvent> OutboxEvents { get; } = new ImmutableRepository<OutboxEvent>(db);
    public IImmutableRepository<RailInboxEvent> RailInbox { get; } = new ImmutableRepository<RailInboxEvent>(db);
    public IRepository<IdempotencyRecord> IdempotencyRecords { get; } = new Repository<IdempotencyRecord>(db);
    public IRepository<ExternalTransfer> ExternalTransfers { get; } = new Repository<ExternalTransfer>(db);
    public IRepository<OutboxDispatchStatus> OutboxStatuses { get; } = new Repository<OutboxDispatchStatus>(db);
    public IRepository<ReconciliationBreak> ReconciliationBreaks { get; } = new Repository<ReconciliationBreak>(db);
    public IRepository<UserDevice> Devices { get; } = new Repository<UserDevice>(db);
    public IRepository<RefreshTokenFamily> TokenFamilies { get; } = new Repository<RefreshTokenFamily>(db);
    public IRepository<RefreshTokenRecord> RefreshTokens { get; } = new Repository<RefreshTokenRecord>(db);
    public IRepository<StepUpChallenge> StepUpChallenges { get; } = new Repository<StepUpChallenge>(db);

    public async Task BeginTransactionAsync(CancellationToken ct = default) =>
        _tx = await db.Database.BeginTransactionAsync(ct);

    public Task<int> SaveChangesAsync(CancellationToken ct = default) =>
        db.SaveChangesAsync(ct);

    public async Task CommitAsync(CancellationToken ct = default)
    {
        if (_tx is not null)
        {
            await _tx.CommitAsync(ct);
            await _tx.DisposeAsync();
            _tx = null;
        }
    }

    public async Task RollbackAsync(CancellationToken ct = default)
    {
        if (_tx is not null)
        {
            await _tx.RollbackAsync(ct);
            await _tx.DisposeAsync();
            _tx = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_tx is not null) await _tx.DisposeAsync();
        await db.DisposeAsync();
    }
}
