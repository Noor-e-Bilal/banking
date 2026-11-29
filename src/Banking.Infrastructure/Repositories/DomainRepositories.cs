using Banking.Domain.Common;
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

        List<Account> locked;
        if (!Db.Database.IsRelational())
        {
            var idList = sortedIds.ToList();
            locked = await Db.Accounts.Where(a => idList.Contains(a.AccountId)).ToListAsync(ct);
            locked = locked.OrderBy(a => a.AccountId).ToList();
        }
        else
        {
            locked = await Db.Accounts
                .FromSqlInterpolated($"""
                    SELECT * FROM accounts
                    WHERE account_id = ANY({sortedIds})
                    ORDER BY account_id ASC
                    FOR UPDATE
                    """)
                .ToListAsync(ct);
        }

        if (locked.Count != sortedIds.Length)
            throw new Banking.Domain.Common.DomainException("ACCOUNT_NOT_FOUND", "One or more accounts do not exist.");

        return locked.ToDictionary(a => a.AccountId);
    }

    public async Task<Account?> GetSystemAccountAsync(AccountType type, string currency, CancellationToken ct = default) =>
        await Db.Accounts.FirstOrDefaultAsync(a => a.AccountType == type && a.Currency == currency, ct);
}

public sealed class LedgerEntryRepository(BankDbContext db) : ImmutableRepository<LedgerEntry>(db), ILedgerEntryRepository
{
    public Task<IReadOnlyList<LedgerEntry>> GetEntriesByAccountAsync(Guid accountId, int limit = 50, CancellationToken ct = default) =>
        GetByAccountAsync(accountId, limit, ct);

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

public sealed class IdempotencyRepository(BankDbContext db) : Repository<IdempotencyRecord>(db), IIdempotencyRepository
{
    public async Task<bool> TryClaimAsync(string key, string requestHash, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
        {
            if (await Db.IdempotencyKeys.AnyAsync(x => x.IdempotencyKey == key, ct))
                return false;
            await Db.IdempotencyKeys.AddAsync(new IdempotencyRecord(key, requestHash), ct);
            await Db.SaveChangesAsync(ct);
            return true;
        }

        var rows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO idempotency_keys (idempotency_key, request_hash, status, created_at)
            VALUES ({key}, {requestHash}, 'IN_PROGRESS', NOW())
            ON CONFLICT (idempotency_key) DO NOTHING
            """, ct);
        return rows == 1;
    }

    public Task<IdempotencyRecord?> GetLockedByKeyAsync(string key, CancellationToken ct = default) =>
        GetLockedAsync(key, ct);

    public async Task<IdempotencyRecord?> GetLockedAsync(string key, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
            return await Db.IdempotencyKeys.FirstOrDefaultAsync(x => x.IdempotencyKey == key, ct);

        return await Db.IdempotencyKeys
            .FromSqlInterpolated($"""
                SELECT * FROM idempotency_keys
                WHERE idempotency_key = {key}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
    }

    public async Task CompleteAsync(string key, int responseCode, string responseBody, CancellationToken ct = default)
    {
        if (!db.Database.IsRelational())
        {
            var rec = await Db.IdempotencyKeys.FirstOrDefaultAsync(x => x.IdempotencyKey == key, ct);
            rec?.Complete(responseCode, responseBody);
            await Db.SaveChangesAsync(ct);
            return;
        }

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE idempotency_keys
            SET status = 'COMPLETED', response_code = {responseCode}, response_body = {responseBody}::jsonb
            WHERE idempotency_key = {key}
            """, ct);
    }
}

public sealed class ExternalTransferRepository(BankDbContext db) : Repository<ExternalTransfer>(db), IExternalTransferRepository
{
    public async Task<ExternalTransfer?> GetLockedByIdAsync(Guid transferId, CancellationToken ct = default) =>
        await Db.ExternalTransfers
            .FromSqlInterpolated($"""
                SELECT * FROM external_transfers
                WHERE transfer_id = {transferId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<ExternalTransfer?> GetLockedByEndToEndIdAsync(string endToEndId, CancellationToken ct = default) =>
        await Db.ExternalTransfers
            .FromSqlInterpolated($"""
                SELECT * FROM external_transfers
                WHERE end_to_end_id = {endToEndId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<IReadOnlyList<ExternalTransfer>> ClaimDueUnknownForInquiryAsync(int batchSize, DateTimeOffset now, CancellationToken ct = default) =>
        await Db.ExternalTransfers
            .FromSqlInterpolated($"""
                SELECT * FROM external_transfers
                WHERE state = 'UNKNOWN' AND next_inquiry_at <= {now}
                ORDER BY next_inquiry_at ASC
                LIMIT {batchSize}
                FOR UPDATE SKIP LOCKED
                """)
            .ToListAsync(ct);

    public Task<IReadOnlyList<ExternalTransfer>> GetDueForStatusInquiryAsync(DateTimeOffset now, int batchSize, CancellationToken ct = default) =>
        ClaimDueUnknownForInquiryAsync(batchSize, now, ct);

    public async Task<IReadOnlyList<ExternalTransfer>> GetByRailForDateAsync(string railName, DateOnly settlementDate, CancellationToken ct = default)
    {
        var start = new DateTimeOffset(settlementDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = start.AddDays(1);
        return await Db.ExternalTransfers
            .AsNoTracking()
            .Where(t => t.RailName == railName && t.CreatedAt >= start && t.CreatedAt < end)
            .ToListAsync(ct);
    }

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

public sealed class OutboxRepository(BankDbContext db) : ImmutableRepository<OutboxEvent>(db), IOutboxRepository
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

    public async Task MarkPublishedAsync(Guid outboxId, CancellationToken ct = default)
    {
        await Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE outbox_events
            SET status = 'PUBLISHED', processed_at = NOW()
            WHERE outbox_id = {outboxId}
            """, ct);
    }

    public async Task MarkFailedAsync(Guid outboxId, string error, DateTimeOffset nextAttempt, CancellationToken ct = default)
    {
        await Db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE outbox_events
            SET attempts = attempts + 1, last_error = {error}, next_attempt_at = {nextAttempt}
            WHERE outbox_id = {outboxId}
            """, ct);
    }
}

public sealed class RailInboxRepository(BankDbContext db) : ImmutableRepository<RailInboxEvent>(db), IRailInboxRepository
{
    public async Task<bool> TryRecordEventAsync(RailInboxEvent evt, CancellationToken ct = default)
    {
        var rows = await Db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO rail_inbox_events (inbox_id, rail_name, rail_event_id, end_to_end_id, payload_json, received_at)
            VALUES ({evt.InboxId}, {evt.RailName}, {evt.RailEventId}, {evt.EndToEndId}, {evt.PayloadJson}::jsonb, {evt.ReceivedAt})
            ON CONFLICT (rail_name, rail_event_id) DO NOTHING
            """, ct);
        return rows == 1;
    }

    public Task<bool> TryRecordEventAsync(string railName, string railEventId, string endToEndId, string payloadJson, CancellationToken ct = default)
    {
        var evt = new RailInboxEvent(railName, railEventId, endToEndId, payloadJson);
        return TryRecordEventAsync(evt, ct);
    }
}

public sealed class AuthChallengeRepository(BankDbContext db) : Repository<AuthChallenge>(db), IAuthChallengeRepository
{
    public async Task<AuthChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default) =>
        await Db.AuthChallenges
            .FromSqlInterpolated($"""
                SELECT * FROM auth_challenges
                WHERE nonce = {nonce}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
}

public sealed class TokenFamilyRepository(BankDbContext db) : Repository<TokenFamily>(db), ITokenFamilyRepository
{
    public async Task<TokenFamily?> GetLockedByIdAsync(Guid familyId, CancellationToken ct = default) =>
        await Db.TokenFamilies
            .FromSqlInterpolated($"""
                SELECT * FROM token_families
                WHERE family_id = {familyId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public Task<TokenFamily?> LockFamilyAsync(Guid familyId, CancellationToken ct = default) =>
        GetLockedByIdAsync(familyId, ct);

    public async Task<IReadOnlyList<TokenFamily>> GetActiveByDeviceAndKeyVersionAsync(string deviceId, int keyVersion, CancellationToken ct = default) =>
        await Db.TokenFamilies
            .Where(f => f.DeviceId == deviceId && f.KeyVersion == keyVersion && !f.IsRevoked)
            .ToListAsync(ct);

    public async Task RevokeAllForDeviceAsync(string deviceId, string reason, CancellationToken ct = default)
    {
        var families = await Db.TokenFamilies.Where(f => f.DeviceId == deviceId && !f.IsRevoked).ToListAsync(ct);
        foreach (var family in families)
        {
            family.Revoke(reason);
            Db.TokenFamilies.Update(family);
        }
    }
}

public sealed class RefreshTokenRepository(BankDbContext db) : Repository<RefreshToken>(db), IRefreshTokenRepository
{
    public async Task<RefreshToken?> GetLockedByHashAsync(string tokenHash, CancellationToken ct = default) =>
        await Db.RefreshTokens
            .FromSqlInterpolated($"""
                SELECT * FROM refresh_tokens
                WHERE token_hash = {tokenHash}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct = default) =>
        await Db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public async Task<RefreshToken?> GetByParentHashAsync(string parentHash, CancellationToken ct = default) =>
        await Db.RefreshTokens.FirstOrDefaultAsync(t => t.ParentTokenHash == parentHash, ct);

    public async Task<RefreshToken?> GetChildByParentHashAsync(string parentHash, CancellationToken ct = default) =>
        await Db.RefreshTokens.FirstOrDefaultAsync(t => t.ParentTokenHash == parentHash, ct);
}

public sealed class UserDeviceRepository(BankDbContext db) : Repository<UserDevice>(db), IUserDeviceRepository
{
    public async Task<UserDevice?> GetByDeviceIdAsync(string deviceId, CancellationToken ct = default) =>
        await Db.UserDevices.FirstOrDefaultAsync(d => d.DeviceId == deviceId, ct);

    public async Task<UserDevice?> GetLockedByDeviceIdAsync(string deviceId, CancellationToken ct = default) =>
        await Db.UserDevices
            .FromSqlInterpolated($"""
                SELECT * FROM user_devices
                WHERE device_id = {deviceId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
}

public sealed class StepUpChallengeRepository(BankDbContext db) : Repository<StepUpChallenge>(db), IStepUpChallengeRepository
{
    public async Task<StepUpChallenge?> GetLockedByNonceAsync(string nonce, CancellationToken ct = default) =>
        await Db.StepUpChallenges
            .FromSqlInterpolated($"""
                SELECT * FROM step_up_challenges
                WHERE nonce = {nonce}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);

    public async Task<StepUpChallenge?> GetLockedByIdAsync(Guid challengeId, CancellationToken ct = default) =>
        await Db.StepUpChallenges
            .FromSqlInterpolated($"""
                SELECT * FROM step_up_challenges
                WHERE challenge_id = {challengeId}
                FOR UPDATE
                """)
            .FirstOrDefaultAsync(ct);
}
