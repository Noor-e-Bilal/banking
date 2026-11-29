using System.Collections.Concurrent;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Banking.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Banking.Tests;

internal sealed class FakeUow : IUnitOfWork
{
    public List<Account> AccountsStore { get; } = new();
    public List<JournalTransaction> JournalsStore { get; } = new();
    public List<LedgerEntry> LedgerEntriesStore { get; } = new();
    public List<IdempotencyRecord> IdempotencyStore { get; } = new();
    public List<ExternalTransfer> ExternalTransfersStore { get; } = new();
    public List<OutboxEvent> OutboxStore { get; } = new();
    public List<RailInboxEvent> InboxStore { get; } = new();
    public List<ReconciliationBreak> BreakStore { get; } = new();
    public List<UserDevice> DeviceStore { get; } = new();
    public List<AuthChallenge> AuthChallengeStore { get; } = new();
    public List<TokenFamily> FamilyStore { get; } = new();
    public List<RefreshToken> RefreshTokenStore { get; } = new();
    public List<StepUpChallenge> StepUpStore { get; } = new();

    public IAccountRepository Accounts { get; }
    public IImmutableRepository<JournalTransaction> Journals { get; }
    public IImmutableRepository<LedgerEntry> LedgerEntries { get; }
    public ILedgerQueryRepository LedgerQueries => (ILedgerQueryRepository)LedgerEntries;
    public IIdempotencyRepository IdempotencyKeys { get; }
    public IExternalTransferRepository ExternalTransfers { get; }
    public IOutboxRepository OutboxEvents { get; }
    public IRailInboxRepository RailInbox { get; }
    public IRepository<ReconciliationBreak> ReconciliationBreaks { get; }
    public IUserDeviceRepository Devices { get; }
    public IAuthChallengeRepository AuthChallenges { get; }
    public ITokenFamilyRepository TokenFamilies { get; }
    public IRefreshTokenRepository RefreshTokens { get; }
    public IStepUpChallengeRepository StepUpChallenges { get; }

    public FakeUow()
    {
        Accounts = new FakeAccountRepo(AccountsStore);
        Journals = new FakeImmutableRepo<JournalTransaction>(JournalsStore);
        var ledgerRepo = new FakeLedgerRepo(LedgerEntriesStore);
        LedgerEntries = ledgerRepo;
        IdempotencyKeys = new FakeIdempotencyRepo(IdempotencyStore);
        ExternalTransfers = new FakeExternalTransferRepo(ExternalTransfersStore);
        OutboxEvents = new FakeOutboxRepo(OutboxStore);
        RailInbox = new FakeRailInboxRepo(InboxStore);
        ReconciliationBreaks = new FakeRepo<ReconciliationBreak>(BreakStore);
        Devices = new FakeUserDeviceRepo(DeviceStore);
        AuthChallenges = new FakeAuthChallengeRepo(AuthChallengeStore);
        TokenFamilies = new FakeTokenFamilyRepo(FamilyStore);
        RefreshTokens = new FakeRefreshTokenRepo(RefreshTokenStore);
        StepUpChallenges = new FakeStepUpRepo(StepUpStore);
    }

    public Task BeginTransactionAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);
    public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal class FakeRepo<T> : IRepository<T> where T : class
{
    protected readonly List<T> Store;
    public FakeRepo(List<T> store) => Store = store;
    public Task AddAsync(T entity, CancellationToken ct = default) { Store.Add(entity); return Task.CompletedTask; }
    public Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) { Store.AddRange(entities); return Task.CompletedTask; }
    public virtual Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        var prop = typeof(T).GetProperties().FirstOrDefault(p => p.Name.EndsWith("Id") && p.PropertyType == typeof(Guid));
        return Task.FromResult(Store.FirstOrDefault(x => prop != null && (Guid)prop.GetValue(x)! == id));
    }
    public Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<T>>(Store.ToList());
    public void Update(T entity) { }
}

internal class FakeImmutableRepo<T> : IImmutableRepository<T> where T : class, IImmutableEntity
{
    protected readonly List<T> Store;
    public FakeImmutableRepo(List<T> store) => Store = store;
    public Task AddAsync(T entity, CancellationToken ct = default) { Store.Add(entity); return Task.CompletedTask; }
    public Task AddRangeAsync(IEnumerable<T> entities, CancellationToken ct = default) { Store.AddRange(entities); return Task.CompletedTask; }
    public Task<T?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult<T?>(default);
    public Task<IReadOnlyList<T>> ListAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<T>>(Store.ToList());
}

internal sealed class FakeAccountRepo : FakeRepo<Account>, IAccountRepository
{
    public FakeAccountRepo(List<Account> store) : base(store) { }
    public Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(IEnumerable<Guid> accountIds, CancellationToken ct = default)
    {
        var ids = accountIds.Distinct().OrderBy(x => x).ToArray();
        var dict = Store.Where(a => ids.Contains(a.AccountId)).ToDictionary(a => a.AccountId);
        if (dict.Count != ids.Length) throw new DomainException("ACCOUNT_NOT_FOUND", "missing");
        return Task.FromResult(dict);
    }
    public Task<Account?> GetSystemAccountAsync(AccountType type, string currency, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(a => a.AccountType == type && a.Currency == currency));
}

internal sealed class FakeLedgerRepo : FakeImmutableRepo<LedgerEntry>, ILedgerEntryRepository
{
    public FakeLedgerRepo(List<LedgerEntry> store) : base(store) { }
    public Task<IReadOnlyList<LedgerEntry>> GetEntriesByAccountAsync(Guid accountId, int limit = 50, CancellationToken ct = default)
        => GetByAccountAsync(accountId, limit, ct);
    public Task<IReadOnlyList<LedgerEntry>> GetByAccountAsync(Guid accountId, int take = 50, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<LedgerEntry>>(Store.Where(e => e.AccountId == accountId).OrderByDescending(e => e.CreatedAt).Take(take).ToList());
    public Task<(long TotalDebits, long TotalCredits)> GetGlobalTotalsAsync(CancellationToken ct = default)
        => Task.FromResult((Store.Where(e => e.Direction == EntryDirection.DEBIT).Sum(e => e.Amount),
                            Store.Where(e => e.Direction == EntryDirection.CREDIT).Sum(e => e.Amount)));
}

internal sealed class FakeIdempotencyRepo : FakeRepo<IdempotencyRecord>, IIdempotencyRepository
{
    public FakeIdempotencyRepo(List<IdempotencyRecord> store) : base(store) { }
    public Task<bool> TryClaimAsync(string key, string requestHash, CancellationToken ct = default)
    {
        if (Store.Any(x => x.IdempotencyKey == key)) return Task.FromResult(false);
        Store.Add(new IdempotencyRecord(key, requestHash));
        return Task.FromResult(true);
    }
    public Task<IdempotencyRecord?> GetLockedAsync(string key, CancellationToken ct = default) => GetLockedByKeyAsync(key, ct);
    public Task<IdempotencyRecord?> GetLockedByKeyAsync(string key, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.IdempotencyKey == key));
    public Task CompleteAsync(string key, int responseCode, string responseBody, CancellationToken ct = default)
    {
        var rec = Store.First(x => x.IdempotencyKey == key);
        rec.Complete(responseCode, responseBody);
        return Task.CompletedTask;
    }
}

internal sealed class FakeExternalTransferRepo : FakeRepo<ExternalTransfer>, IExternalTransferRepository
{
    public FakeExternalTransferRepo(List<ExternalTransfer> store) : base(store) { }
    public Task<ExternalTransfer?> GetLockedByIdAsync(Guid transferId, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.TransferId == transferId));
    public Task<ExternalTransfer?> GetLockedByEndToEndIdAsync(string endToEndId, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.EndToEndId == endToEndId));
    public Task<IReadOnlyList<ExternalTransfer>> ClaimDueUnknownForInquiryAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ExternalTransfer>>(Store.Where(x => x.State == ExternalTransferState.UNKNOWN && x.NextInquiryAt <= now).Take(batchSize).ToList());
    public Task<IReadOnlyList<ExternalTransfer>> GetDueForStatusInquiryAsync(DateTimeOffset now, int batchSize, CancellationToken ct = default)
        => ClaimDueUnknownForInquiryAsync(batchSize, now, ct);
    public Task<IReadOnlyList<ExternalTransfer>> GetByRailForDateAsync(string railName, DateOnly settlementDate, CancellationToken ct = default)
    {
        var start = new DateTimeOffset(settlementDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        return Task.FromResult<IReadOnlyList<ExternalTransfer>>(Store.Where(t => t.RailName == railName && t.CreatedAt >= start && t.CreatedAt < end).ToList());
    }
    public Task<IReadOnlyList<ExternalTransfer>> GetByDateRangeAsync(DateOnly date, CancellationToken ct = default)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        return Task.FromResult<IReadOnlyList<ExternalTransfer>>(Store.Where(t => t.CreatedAt >= start && t.CreatedAt < end).ToList());
    }
}

internal sealed class FakeOutboxRepo : FakeImmutableRepo<OutboxEvent>, IOutboxRepository
{
    public FakeOutboxRepo(List<OutboxEvent> store) : base(store) { }
    public Task<IReadOnlyList<OutboxEvent>> ClaimPendingBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<OutboxEvent>>(Store.Where(x => x.Status == "PENDING" && x.NextAttemptAt <= now).Take(batchSize).ToList());
    public Task MarkPublishedAsync(Guid outboxId, CancellationToken ct = default)
    {
        var e = Store.First(x => x.OutboxId == outboxId);
        typeof(OutboxEvent).GetProperty("Status")!.SetValue(e, "PUBLISHED");
        return Task.CompletedTask;
    }
    public Task MarkFailedAsync(Guid outboxId, string error, DateTimeOffset nextAttempt, CancellationToken ct = default)
    {
        var e = Store.First(x => x.OutboxId == outboxId);
        typeof(OutboxEvent).GetProperty("LastError")!.SetValue(e, error);
        typeof(OutboxEvent).GetProperty("NextAttemptAt")!.SetValue(e, nextAttempt);
        typeof(OutboxEvent).GetProperty("Attempts")!.SetValue(e, e.Attempts + 1);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRailInboxRepo : FakeImmutableRepo<RailInboxEvent>, IRailInboxRepository
{
    public FakeRailInboxRepo(List<RailInboxEvent> store) : base(store) { }
    public Task<bool> TryRecordEventAsync(RailInboxEvent evt, CancellationToken ct = default)
    {
        if (Store.Any(x => x.RailName == evt.RailName && x.RailEventId == evt.RailEventId)) return Task.FromResult(false);
        Store.Add(evt); return Task.FromResult(true);
    }
    public Task<bool> TryRecordEventAsync(string railName, string railEventId, string endToEndId, string payloadJson, CancellationToken ct = default)
        => TryRecordEventAsync(new RailInboxEvent(railName, railEventId, endToEndId, payloadJson), ct);
}

internal sealed class FakeUserDeviceRepo : FakeRepo<UserDevice>, IUserDeviceRepository
{
    public FakeUserDeviceRepo(List<UserDevice> store) : base(store) { }
    public Task<UserDevice?> GetByDeviceIdAsync(string deviceId, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.DeviceId == deviceId));
    public Task<UserDevice?> GetLockedByDeviceIdAsync(string deviceId, CancellationToken ct = default) => GetByDeviceIdAsync(deviceId, ct);
}

internal sealed class FakeAuthChallengeRepo : FakeRepo<AuthChallenge>, IAuthChallengeRepository
{
    public FakeAuthChallengeRepo(List<AuthChallenge> store) : base(store) { }
    public Task<AuthChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.Nonce == nonce));
}

internal sealed class FakeTokenFamilyRepo : FakeRepo<TokenFamily>, ITokenFamilyRepository
{
    public FakeTokenFamilyRepo(List<TokenFamily> store) : base(store) { }
    public Task<TokenFamily?> GetLockedByIdAsync(Guid familyId, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.FamilyId == familyId));
    public Task<TokenFamily?> LockFamilyAsync(Guid familyId, CancellationToken ct = default) => GetLockedByIdAsync(familyId, ct);
    public Task<IReadOnlyList<TokenFamily>> GetActiveByDeviceAndKeyVersionAsync(string deviceId, int keyVersion, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TokenFamily>>(Store.Where(f => f.DeviceId == deviceId && f.KeyVersion == keyVersion && !f.IsRevoked).ToList());
    public Task RevokeAllForDeviceAsync(string deviceId, string reason, CancellationToken ct = default)
    {
        foreach (var f in Store.Where(f => f.DeviceId == deviceId && !f.IsRevoked)) f.Revoke(reason);
        return Task.CompletedTask;
    }
}

internal sealed class FakeRefreshTokenRepo : FakeRepo<RefreshToken>, IRefreshTokenRepository
{
    public FakeRefreshTokenRepo(List<RefreshToken> store) : base(store) { }
    public Task<RefreshToken?> GetLockedByHashAsync(string tokenHash, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.TokenHash == tokenHash));
    public Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct = default) => GetLockedByHashAsync(tokenHash, ct);
    public Task<RefreshToken?> GetByParentHashAsync(string parentHash, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.ParentTokenHash == parentHash));
    public Task<RefreshToken?> GetChildByParentHashAsync(string parentHash, CancellationToken ct = default) => GetByParentHashAsync(parentHash, ct);
}

internal sealed class FakeStepUpRepo : FakeRepo<StepUpChallenge>, IStepUpChallengeRepository
{
    public FakeStepUpRepo(List<StepUpChallenge> store) : base(store) { }
    public Task<StepUpChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.Nonce == nonce));
    public Task<StepUpChallenge?> GetLockedByIdAsync(Guid challengeId, CancellationToken ct = default)
        => Task.FromResult(Store.FirstOrDefault(x => x.ChallengeId == challengeId));
}
