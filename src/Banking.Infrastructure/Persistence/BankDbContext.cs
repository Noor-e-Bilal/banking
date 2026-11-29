using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Microsoft.EntityFrameworkCore;

namespace Banking.Infrastructure.Persistence;

public sealed class BankDbContext(DbContextOptions<BankDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<JournalTransaction> JournalTransactions => Set<JournalTransaction>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<IdempotencyRecord> IdempotencyKeys => Set<IdempotencyRecord>();

    public DbSet<ExternalTransfer> ExternalTransfers => Set<ExternalTransfer>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<RailInboxEvent> RailInboxEvents => Set<RailInboxEvent>();
    public DbSet<ReconciliationBreak> ReconciliationBreaks => Set<ReconciliationBreak>();

    public DbSet<UserDevice> UserDevices => Set<UserDevice>();
    public DbSet<AuthChallenge> AuthChallenges => Set<AuthChallenge>();
    public DbSet<TokenFamily> TokenFamilies => Set<TokenFamily>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<StepUpChallenge> StepUpChallenges => Set<StepUpChallenge>();

    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        EnforceImmutabilityGuard();
        return base.SaveChangesAsync(ct);
    }

    public override int SaveChanges()
    {
        EnforceImmutabilityGuard();
        return base.SaveChanges();
    }

    private void EnforceImmutabilityGuard()
    {
        var illegal = ChangeTracker.Entries<IImmutableEntity>()
            .Where(e => e.State is EntityState.Modified or EntityState.Deleted)
            .ToList();

        if (illegal.Count > 0)
        {
            var names = string.Join(", ", illegal.Select(e => e.Entity.GetType().Name).Distinct());
            throw new DomainException("IMMUTABILITY_VIOLATION",
                $"Append-only entity mutation blocked by DbContext guard: {names}");
        }
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Account>(e =>
        {
            e.ToTable("accounts");
            e.HasKey(x => x.AccountId);
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.OwnerId).HasColumnName("owner_id");
            e.Property(x => x.AccountType).HasColumnName("account_type").HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3);
            e.Property(x => x.LedgerBalance).HasColumnName("ledger_balance");
            e.Property(x => x.PendingHolds).HasColumnName("pending_holds");
            e.Property(x => x.OverdraftLimit).HasColumnName("overdraft_limit");
            e.Property(x => x.Status).HasColumnName("status").HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Version).HasColumnName("version").IsConcurrencyToken();
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Ignore(x => x.AvailableBalance);
            e.HasCheckConstraint("chk_overdraft_non_negative", "overdraft_limit >= 0");
            e.HasCheckConstraint("chk_available_balance_non_negative", "(ledger_balance - pending_holds + overdraft_limit) >= 0");
        });

        b.Entity<JournalTransaction>(e =>
        {
            e.ToTable("journal_transactions");
            e.HasKey(x => x.TransactionId);
            e.Property(x => x.TransactionId).HasColumnName("transaction_id");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.Property(x => x.ReferenceType).HasColumnName("reference_type").HasMaxLength(32);
            e.Property(x => x.ReversedTransactionId).HasColumnName("reversed_tx_id");
            e.Property(x => x.Narrative).HasColumnName("narrative");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasMany(x => x.Entries).WithOne().HasForeignKey(x => x.TransactionId);
        });

        b.Entity<LedgerEntry>(e =>
        {
            e.ToTable("ledger_entries");
            e.HasKey(x => x.EntryId);
            e.Property(x => x.EntryId).HasColumnName("entry_id");
            e.Property(x => x.TransactionId).HasColumnName("transaction_id");
            e.Property(x => x.AccountId).HasColumnName("account_id");
            e.Property(x => x.Direction).HasColumnName("direction").HasConversion<string>().HasMaxLength(6);
            e.Property(x => x.Amount).HasColumnName("amount");
            e.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3);
            e.Property(x => x.ValueDate).HasColumnName("value_date");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.AccountId, x.CreatedAt });
            e.HasCheckConstraint("chk_ledger_amount_positive", "amount > 0");
        });

        b.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("idempotency_keys");
            e.HasKey(x => x.IdempotencyKey);
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasMaxLength(64);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16);
            e.Property(x => x.ResponseCode).HasColumnName("response_code");
            e.Property(x => x.ResponseBody).HasColumnName("response_body").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<ExternalTransfer>(e =>
        {
            e.ToTable("external_transfers");
            e.HasKey(x => x.TransferId);
            e.Property(x => x.TransferId).HasColumnName("transfer_id");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(128);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.Property(x => x.EndToEndId).HasColumnName("end_to_end_id").HasMaxLength(64);
            e.HasIndex(x => x.EndToEndId).IsUnique();
            e.Property(x => x.SenderAccountId).HasColumnName("sender_account_id");
            e.Property(x => x.TransitAccountId).HasColumnName("transit_account_id");
            e.Property(x => x.SettlementAccountId).HasColumnName("settlement_account_id");
            e.Property(x => x.BeneficiaryIban).HasColumnName("beneficiary_iban").HasMaxLength(34);
            e.Property(x => x.RailName).HasColumnName("rail_name").HasMaxLength(32);
            e.Property(x => x.AmountMinorUnits).HasColumnName("amount_minor_units");
            e.Property(x => x.FeeMinorUnits).HasColumnName("fee_minor_units");
            e.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3);
            e.Property(x => x.State).HasColumnName("state").HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.FailureReason).HasColumnName("failure_reason");
            e.Property(x => x.InquiryAttempts).HasColumnName("inquiry_attempts");
            e.Property(x => x.NextInquiryAt).HasColumnName("next_inquiry_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.HasIndex(x => new { x.State, x.NextInquiryAt });
            e.HasCheckConstraint("chk_ext_amount_positive", "amount_minor_units > 0");
        });

        b.Entity<OutboxEvent>(e =>
        {
            e.ToTable("outbox_events");
            e.HasKey(x => x.OutboxId);
            e.Property(x => x.OutboxId).HasColumnName("outbox_id");
            e.Property(x => x.AggregateType).HasColumnName("aggregate_type").HasMaxLength(64);
            e.Property(x => x.AggregateId).HasColumnName("aggregate_id");
            e.Property(x => x.EventType).HasColumnName("event_type").HasMaxLength(64);
            e.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16);
            e.Property(x => x.Attempts).HasColumnName("attempts");
            e.Property(x => x.NextAttemptAt).HasColumnName("next_attempt_at");
            e.Property(x => x.LastError).HasColumnName("last_error");
            e.Property(x => x.PublishedAt).HasColumnName("processed_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => new { x.Status, x.NextAttemptAt });
        });

        b.Entity<RailInboxEvent>(e =>
        {
            e.ToTable("rail_inbox_events");
            e.HasKey(x => x.InboxId);
            e.Property(x => x.InboxId).HasColumnName("inbox_id");
            e.Property(x => x.RailName).HasColumnName("rail_name").HasMaxLength(32);
            e.Property(x => x.RailEventId).HasColumnName("rail_event_id").HasMaxLength(128);
            e.HasIndex(x => new { x.RailName, x.RailEventId }).IsUnique();
            e.Property(x => x.EndToEndId).HasColumnName("end_to_end_id").HasMaxLength(64);
            e.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("jsonb");
            e.Property(x => x.ReceivedAt).HasColumnName("received_at");
        });

        b.Entity<ReconciliationBreak>(e =>
        {
            e.ToTable("reconciliation_breaks");
            e.HasKey(x => x.BreakId);
            e.Property(x => x.BreakId).HasColumnName("break_id");
            e.Property(x => x.RailName).HasColumnName("rail_name").HasMaxLength(32);
            e.Property(x => x.SettlementDate).HasColumnName("settlement_date");
            e.Property(x => x.EndToEndId).HasColumnName("end_to_end_id").HasMaxLength(64);
            e.Property(x => x.BreakType).HasColumnName("break_type").HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.ExpectedAmount).HasColumnName("expected_amount");
            e.Property(x => x.ActualAmount).HasColumnName("actual_amount");
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(16);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<UserDevice>(e =>
        {
            e.ToTable("user_devices");
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.DeviceId).HasColumnName("device_id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.PublicKeyPem).HasColumnName("public_key_pem");
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.KeyStatus).HasColumnName("key_status").HasConversion<string>().HasMaxLength(24);
            e.Property(x => x.RegisteredAt).HasColumnName("registered_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
        });

        b.Entity<AuthChallenge>(e =>
        {
            e.ToTable("auth_challenges");
            e.HasKey(x => x.ChallengeId);
            e.Property(x => x.ChallengeId).HasColumnName("challenge_id");
            e.Property(x => x.DeviceId).HasColumnName("device_id");
            e.Property(x => x.Nonce).HasColumnName("nonce").HasMaxLength(128);
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.Consumed).HasColumnName("consumed");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => x.Nonce).IsUnique();
        });

        b.Entity<TokenFamily>(e =>
        {
            e.ToTable("token_families");
            e.HasKey(x => x.FamilyId);
            e.Property(x => x.FamilyId).HasColumnName("family_id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.DeviceId).HasColumnName("device_id");
            e.Property(x => x.KeyVersion).HasColumnName("key_version");
            e.Property(x => x.IsRevoked).HasColumnName("is_revoked");
            e.Property(x => x.RevocationReason).HasColumnName("revocation_reason");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.TokenId);
            e.Property(x => x.TokenId).HasColumnName("token_id");
            e.Property(x => x.FamilyId).HasColumnName("family_id");
            e.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(64);
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.ParentTokenId).HasColumnName("parent_token_id");
            e.Property(x => x.ReplacedByRawToken).HasColumnName("replaced_by_raw_token");
            e.Property(x => x.UsedAt).HasColumnName("used_at");
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });

        b.Entity<StepUpChallenge>(e =>
        {
            e.ToTable("step_up_challenges");
            e.HasKey(x => x.ChallengeId);
            e.Property(x => x.ChallengeId).HasColumnName("challenge_id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.DeviceId).HasColumnName("device_id");
            e.Property(x => x.Action).HasColumnName("action").HasMaxLength(64);
            e.Property(x => x.BeneficiaryIban).HasColumnName("beneficiary_iban").HasMaxLength(34);
            e.Property(x => x.AmountMinorUnits).HasColumnName("amount_minor_units");
            e.Property(x => x.Currency).HasColumnName("currency").HasMaxLength(3);
            e.Property(x => x.Nonce).HasColumnName("nonce").HasMaxLength(128);
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.IsConsumed).HasColumnName("is_consumed");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
        });
    }
}
