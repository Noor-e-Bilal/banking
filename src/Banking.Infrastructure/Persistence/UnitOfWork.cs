using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Banking.Infrastructure.Repositories;
using Microsoft.EntityFrameworkCore.Storage;

namespace Banking.Infrastructure.Persistence;

public sealed class UnitOfWork(BankDbContext db) : IUnitOfWork
{
    private IDbContextTransaction? _tx;

    public IAccountRepository Accounts { get; } = new AccountRepository(db);
    public IImmutableRepository<JournalTransaction> Journals { get; } = new ImmutableRepository<JournalTransaction>(db);
    public IImmutableRepository<LedgerEntry> LedgerEntries { get; } = new LedgerEntryRepository(db);
    public ILedgerQueryRepository LedgerQueries => (ILedgerQueryRepository)LedgerEntries;
    public IIdempotencyRepository IdempotencyKeys { get; } = new IdempotencyRepository(db);

    public IExternalTransferRepository ExternalTransfers { get; } = new ExternalTransferRepository(db);
    public IOutboxRepository OutboxEvents { get; } = new OutboxRepository(db);
    public IRailInboxRepository RailInbox { get; } = new RailInboxRepository(db);
    public IRepository<ReconciliationBreak> ReconciliationBreaks { get; } = new Repository<ReconciliationBreak>(db);

    public IUserDeviceRepository Devices { get; } = new UserDeviceRepository(db);
    public IRepository<AuthChallenge> AuthChallenges { get; } = new Repository<AuthChallenge>(db);
    public ITokenFamilyRepository TokenFamilies { get; } = new TokenFamilyRepository(db);
    public IRefreshTokenRepository RefreshTokens { get; } = new RefreshTokenRepository(db);
    public IStepUpChallengeRepository StepUpChallenges { get; } = new StepUpChallengeRepository(db);

    public async Task BeginTransactionAsync(CancellationToken ct = default)
    {
        if (_tx is not null) return;
        _tx = await db.Database.BeginTransactionAsync(ct);
    }

    public Task<int> SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);

    public async Task CommitAsync(CancellationToken ct = default)
    {
        await db.SaveChangesAsync(ct);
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
        if (_tx is not null)
        {
            await _tx.DisposeAsync();
            _tx = null;
        }
        await db.DisposeAsync();
    }
}
