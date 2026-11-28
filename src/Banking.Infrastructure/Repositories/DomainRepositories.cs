using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Banking.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Banking.Infrastructure.Repositories;

public sealed class AccountRepository(BankDbContext db) : Repository<Account>(db), IAccountRepository
{
    public async Task<Dictionary<Guid, Account>> LockAccountsInOrderAsync(IEnumerable<Guid> accountIds, CancellationToken ct = default)
    {
        var sortedIds = accountIds.Distinct().OrderBy(id => id).ToArray();
        if (sortedIds.Length == 0) return new Dictionary<Guid, Account>();

        var locked = await Db.Accounts
            .FromSqlInterpolated($"""
                SELECT * FROM accounts
                WHERE account_id = ANY({sortedIds})
                ORDER BY account_id ASC
                FOR UPDATE
                """)
            .ToListAsync(ct);

        if (locked.Count != sortedIds.Length)
            throw new Banking.Domain.Common.DomainException("ACCOUNT_NOT_FOUND", "One or more accounts do not exist.");

        return locked.ToDictionary(a => a.AccountId);
    }

    public async Task<Account?> GetSystemAccountAsync(AccountType type, string currency, CancellationToken ct = default) =>
        await Db.Accounts.FirstOrDefaultAsync(a => a.AccountType == type && a.Currency == currency, ct);
}

public sealed class LedgerEntryRepository(BankDbContext db) : ImmutableRepository<LedgerEntry>(db), ILedgerEntryRepository
{
    public async Task<IReadOnlyList<LedgerEntry>> GetByAccountAsync(Guid accountId, int take = 50, CancellationToken ct = default) =>
        await Db.LedgerEntries
            .AsNoTracking()
            .Where(e => e.AccountId == accountId)
            .OrderByDescending(e => e.CreatedAt)
            .Take(take)
            .ToListAsync(ct);

    public async Task<(long TotalDebits, long TotalCredits)> GetGlobalTotalsAsync(CancellationToken ct = default)
    {
        var debits = await Db.LedgerEntries.Where(e => e.Direction == EntryDirection.DEBIT).SumAsync(e => (long?)e.Amount, ct) ?? 0L;
        var credits = await Db.LedgerEntries.Where(e => e.Direction == EntryDirection.CREDIT).SumAsync(e => (long?)e.Amount, ct) ?? 0L;
        return (debits, credits);
    }
}

public sealed class IdempotencyRepository(BankDbContext db) : IIdempotencyRepository
{
    public async Task<bool> TryClaimAsync(string key, string requestHash, CancellationToken ct = default)
    {
        var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO idempotency_keys (idempotency_key, request_hash, status, created_at)
            VALUES ({key}, {requestHash}, 'IN_PROGRESS', NOW())
            ON CONFLICT (idempotency_key) DO NOTHING
            """, ct);
        return rows == 1;
    }

    public async Task<IdempotencyRecord?> LockByKeyAsync(string key, CancellationToken ct = default) =>
        await db.IdempotencyKeys
            .FromSqlInterpolated($"""
                SELECT * FROM idempotency_keys
                WHERE idempotency_key = {key}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task CompleteAsync(string key, int responseCode, string responseBody, CancellationToken ct = default)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE idempotency_keys
            SET status = 'COMPLETED', response_code = {responseCode}, response_body = {responseBody}::jsonb
            WHERE idempotency_key = {key}
            """, ct);
    }
}

public sealed class ExternalTransferRepository(BankDbContext db) : Repository<ExternalTransfer>(db), IExternalTransferRepository
{
    public async Task<ExternalTransfer?> LockByEndToEndIdAsync(string endToEndId, CancellationToken ct = default) =>
        await Db.ExternalTransfers
            .FromSqlInterpolated($"""
                SELECT * FROM external_transfers
                WHERE end_to_end_id = {endToEndId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ExternalTransfer>> GetDueForStatusInquiryAsync(DateTimeOffset now, int batchSize, CancellationToken ct = default) =>
        await Db.ExternalTransfers
            .FromSqlInterpolated($"""
                SELECT * FROM external_transfers
                WHERE state = 'UNKNOWN' AND next_inquiry_at <= {now}
                ORDER BY next_inquiry_at ASC
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ExternalTransfer>> GetByDateRangeAsync(DateOnly date, CancellationToken ct = default)
    {
        var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        return await Db.ExternalTransfers
            .AsNoTracking()
            .Where(t => t.CreatedAt >= start && t.CreatedAt < end)
            .ToListAsync(ct);
    }
}

public sealed class OutboxRepository(BankDbContext db) : Repository<OutboxEvent>(db), IOutboxRepository
{
    public async Task<IReadOnlyList<OutboxEvent>> ClaimPendingBatchAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default) =>
        await Db.OutboxEvents
            .FromSqlInterpolated($"""
                SELECT * FROM outbox_events
                WHERE status = 'PENDING' AND next_attempt_at <= {now}
                ORDER BY created_at ASC
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);
}

public sealed class RailInboxRepository(BankDbContext db) : IRailInboxRepository
{
    public async Task<bool> TryRecordEventAsync(RailInboxEvent inboxEvent, CancellationToken ct = default)
    {
        var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO rail_inbox_events (inbox_id, rail_id, external_event_id, end_to_end_id, event_type, raw_payload, received_at)
            VALUES ({inboxEvent.InboxId}, {inboxEvent.RailId}, {inboxEvent.ExternalEventId}, {inboxEvent.EndToEndId}, {inboxEvent.EventType}, {inboxEvent.RawPayload}::jsonb, {inboxEvent.ReceivedAt})
            ON CONFLICT (rail_id, external_event_id) DO NOTHING
            """, ct);
        return rows == 1;
    }
}

public sealed class TokenFamilyRepository(BankDbContext db) : Repository<TokenFamily>(db), ITokenFamilyRepository
{
    public async Task<TokenFamily?> LockFamilyAsync(Guid familyId, CancellationToken ct = default) =>
        await Db.TokenFamilies
            .FromSqlInterpolated($"""
                SELECT * FROM token_families
                WHERE family_id = {familyId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<TokenFamily>> GetActiveByDeviceAndKeyVersionAsync(Guid deviceId, int keyVersion, CancellationToken ct = default) =>
        await Db.TokenFamilies
            .Where(f => f.DeviceId == deviceId && f.KeyVersion == keyVersion && !f.Revoked)
            .ToListAsync(ct);
}

public sealed class RefreshTokenRepository(BankDbContext db) : Repository<RefreshToken>(db), IRefreshTokenRepository
{
    public async Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct = default) =>
        await Db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);
}
