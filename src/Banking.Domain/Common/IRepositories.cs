using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Domain.Common;

// Append-only repository: strictly for immutable entities (no Update/Remove)
public interface IImmutableRepository<T> where T : class, IImmutableEntity
{
    Task AddAsync(T entity, CancellationToken ct = default);
    Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default);
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default);
}

// Standard mutable repository: does NOT inherit IImmutableRepository<T> so mutable entities don't require IImmutableEntity
public interface IRepository<T> where T : class
{
    Task AddAsync(T entity, CancellationToken ct = default);
    Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default);
    Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default);
    void Update(T entity);
}

public interface IAccountRepository : IRepository<Account>
{
    Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(IEnumerable<Guid> accountIds, CancellationToken ct = default);
    Task<Account?> GetSystemAccountAsync(AccountType type, string currency, CancellationToken ct = default);
}

public interface ILedgerQueryRepository
{
    Task<IReadOnlyList<LedgerEntry>> GetEntriesByAccountAsync(Guid accountId, int limit = 50, CancellationToken ct = default);
    Task<IReadOnlyList<LedgerEntry>> GetByAccountAsync(Guid accountId, int take = 50, CancellationToken ct = default);
    Task<(long TotalDebits, long TotalCredits)> GetGlobalTotalsAsync(CancellationToken ct = default);
}

public interface ILedgerEntryRepository : IImmutableRepository<LedgerEntry>, ILedgerQueryRepository
{
}

public interface IIdempotencyRepository : IRepository<IdempotencyRecord>
{
    Task<bool> TryClaimAsync(string key, string requestHash, CancellationToken ct = default);
    Task<IdempotencyRecord?> GetLockedAsync(string key, CancellationToken ct = default);
    Task<IdempotencyRecord?> GetLockedByKeyAsync(string key, CancellationToken ct = default);
    Task CompleteAsync(string key, int responseCode, string responseBody, CancellationToken ct = default);
}

public interface IExternalTransferRepository : IRepository<ExternalTransfer>
{
    Task<ExternalTransfer?> GetLockedByIdAsync(Guid transferId, CancellationToken ct = default);
    Task<ExternalTransfer?> GetLockedByEndToEndIdAsync(string endToEndId, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalTransfer>> ClaimDueUnknownForInquiryAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalTransfer>> GetDueForStatusInquiryAsync(DateTimeOffset now, int batchSize, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalTransfer>> GetByRailForDateAsync(string railName, DateOnly settlementDate, CancellationToken ct = default);
    Task<IReadOnlyList<ExternalTransfer>> GetByDateRangeAsync(DateOnly date, CancellationToken ct = default);
}

public interface IOutboxRepository : IImmutableRepository<OutboxEvent>
{
    Task<IReadOnlyList<OutboxEvent>> ClaimPendingBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default);
    Task MarkPublishedAsync(Guid outboxId, CancellationToken ct = default);
    Task MarkFailedAsync(Guid outboxId, string error, DateTimeOffset nextAttempt, CancellationToken ct = default);
}

public interface IRailInboxRepository : IImmutableRepository<RailInboxEvent>
{
    Task<bool> TryRecordEventAsync(RailInboxEvent evt, CancellationToken ct = default);
    Task<bool> TryRecordEventAsync(string railName, string railEventId, string endToEndId, string payloadJson, CancellationToken ct = default);
}

public interface ITokenFamilyRepository : IRepository<TokenFamily>
{
    Task<TokenFamily?> GetLockedByIdAsync(Guid familyId, CancellationToken ct = default);
    Task<TokenFamily?> LockFamilyAsync(Guid familyId, CancellationToken ct = default);
    Task<IReadOnlyList<TokenFamily>> GetActiveByDeviceAndKeyVersionAsync(string deviceId, int keyVersion, CancellationToken ct = default);
    Task RevokeAllForDeviceAsync(string deviceId, string reason, CancellationToken ct = default);
}

public interface IRefreshTokenRepository : IRepository<RefreshToken>
{
    Task<RefreshToken?> GetLockedByHashAsync(string tokenHash, CancellationToken ct = default);
    Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct = default);
    Task<RefreshToken?> GetByParentHashAsync(string parentHash, CancellationToken ct = default);
    Task<RefreshToken?> GetChildByParentHashAsync(string parentHash, CancellationToken ct = default);
}

public interface IAuthChallengeRepository : IRepository<AuthChallenge>
{
    Task<AuthChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default);
}

public interface IUserDeviceRepository : IRepository<UserDevice>
{
    Task<UserDevice?> GetByDeviceIdAsync(string deviceId, CancellationToken ct = default);
    Task<UserDevice?> GetLockedByDeviceIdAsync(string deviceId, CancellationToken ct = default);
}

public interface IStepUpChallengeRepository : IRepository<StepUpChallenge>
{
    Task<StepUpChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default);
    Task<StepUpChallenge?> GetLockedByIdAsync(Guid challengeId, CancellationToken ct = default);
}
