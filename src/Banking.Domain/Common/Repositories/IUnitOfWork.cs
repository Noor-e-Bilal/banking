using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Domain.Common.Repositories;

/// <summary>
/// Coordinates a single DbContext and explicit database transaction across
/// immutable append-only repositories and mutable state repositories.
/// </summary>
public interface IUnitOfWork : IAsyncDisposable
{
    // Feature 1: Ledger & Idempotency
    IAccountRepository Accounts { get; }
    IImmutableRepository<JournalTransaction> JournalTransactions { get; }
    IImmutableRepository<LedgerEntry> LedgerEntries { get; }
    IRepository<IdempotencyRecord> IdempotencyRecords { get; }

    // Feature 2: External Transfers, Outbox, Inbox & Reconciliation
    IRepository<ExternalTransfer> ExternalTransfers { get; }
    IImmutableRepository<OutboxEvent> OutboxEvents { get; }
    IImmutableRepository<RailInboxEvent> RailInboxEvents { get; }
    IRepository<ReconciliationBreak> ReconciliationBreaks { get; }

    // Feature 3: Device-Bound Auth & Step-Up
    IRepository<UserDevice> UserDevices { get; }
    IRepository<TokenFamily> TokenFamilies { get; }
    IRepository<RefreshToken> RefreshTokens { get; }
    IRepository<StepUpChallenge> StepUpChallenges { get; }

    Task BeginTransactionAsync(CancellationToken ct = default);
    Task<int> SaveChangesAsync(CancellationToken ct = default);
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}
