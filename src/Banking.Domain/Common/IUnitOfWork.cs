using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Domain.Common;

public interface IUnitOfWork : IAsyncDisposable
{
    // Feature 1
    IAccountRepository Accounts { get; }
    IImmutableRepository<JournalTransaction> Journals { get; }
    IImmutableRepository<LedgerEntry> LedgerEntries { get; }
    ILedgerQueryRepository LedgerQueries { get; }
    IIdempotencyRepository IdempotencyKeys { get; }

    // Feature 2
    IExternalTransferRepository ExternalTransfers { get; }
    IOutboxRepository OutboxEvents { get; }
    IRailInboxRepository RailInbox { get; }
    IRepository<ReconciliationBreak> ReconciliationBreaks { get; }

    // Feature 3
    IUserDeviceRepository Devices { get; }
    IRepository<AuthChallenge> AuthChallenges { get; }
    ITokenFamilyRepository TokenFamilies { get; }
    IRefreshTokenRepository RefreshTokens { get; }
    IStepUpChallengeRepository StepUpChallenges { get; }

    Task BeginTransactionAsync(CancellationToken ct = default);
    Task<int> SaveChangesAsync(CancellationToken ct = default);
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}
