using Banking.Domain.Common;
using Banking.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Banking.Infrastructure.Persistence;

public sealed class BankDbContext(DbContextOptions<BankDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<JournalTransaction> JournalTransactions => Set<JournalTransaction>();
    public DbSet<LedgerEntry> LedgerEntries => Set<LedgerEntry>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<ExternalTransfer> ExternalTransfers => Set<ExternalTransfer>();
    public DbSet<OutboxEvent> OutboxEvents => Set<OutboxEvent>();
    public DbSet<OutboxDispatchStatus> OutboxDispatchStatuses => Set<OutboxDispatchStatus>();
    public DbSet<RailInboxEvent> RailInboxEvents => Set<RailInboxEvent>();
    public DbSet<ReconciliationBreak> ReconciliationBreaks => Set<ReconciliationBreak>();
    public DbSet<UserDevice> UserDevices => Set<UserDevice>();
    public DbSet<RefreshTokenFamily> RefreshTokenFamilies => Set<RefreshTokenFamily>();
    public DbSet<RefreshTokenRecord> RefreshTokenRecords => Set<RefreshTokenRecord>();
    public DbSet<StepUpChallenge> StepUpChallenges => Set<StepUpChallenge>();

    public override Task<int> SaveChangesAsync(CancellationToken ct = default)
    {
        var illegalMutations = ChangeTracker.Entries<IImmutableEntity>()
            .Where(e => e.State is EntityState.Modified or EntityState.Deleted)
            .ToList();

        if (illegalMutations.Count > 0)
        {
            throw new InvalidOperationException(
                $"Immutability violation: {illegalMutations.Entity.GetType().Name} cannot be updated or deleted.");
        }

        return base.SaveChangesAsync(ct);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Account>(e =>
        {
            e.ToTable("accounts");
            e.HasKey(x => x.AccountId);
            e.Property(x => x.RowVersion).IsRowVersion();
        });

        modelBuilder.Entity<JournalTransaction>(e =>
        {
            e.ToTable("journal_transactions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
        });

        modelBuilder.Entity<LedgerEntry>(e =>
        {
            e.ToTable("ledger_entries");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("idempotency_keys");
            e.HasKey(x => x.IdempotencyKey);
        });

        modelBuilder.Entity<ExternalTransfer>(e =>
        {
            e.ToTable("external_transfers");
            e.HasKey(x => x.TransferId);
            e.HasIndex(x => x.EndToEndId).IsUnique();
        });

        modelBuilder.Entity<OutboxEvent>(e =>
        {
            e.ToTable("outbox_events");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<OutboxDispatchStatus>(e =>
        {
            e.ToTable("outbox_dispatch_statuses");
            e.HasKey(x => x.OutboxEventId);
        });

        modelBuilder.Entity<RailInboxEvent>(e =>
        {
            e.ToTable("rail_inbox_events");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.RailName, x.ExternalEventId }).IsUnique();
        });

        modelBuilder.Entity<ReconciliationBreak>(e =>
        {
            e.ToTable("reconciliation_breaks");
            e.HasKey(x => x.BreakId);
        });

        modelBuilder.Entity<UserDevice>(e =>
        {
            e.ToTable("user_devices");
            e.HasKey(x => x.DeviceId);
        });

        modelBuilder.Entity<RefreshTokenFamily>(e =>
        {
            e.ToTable("refresh_token_families");
            e.HasKey(x => x.FamilyId);
        });

        modelBuilder.Entity<RefreshTokenRecord>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.TokenHash);
        });

        modelBuilder.Entity<StepUpChallenge>(e =>
        {
            e.ToTable("step_up_challenges");
            e.HasKey(x => x.ChallengeId);
        });
    }
}
