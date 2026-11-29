using Banking.Application.Common;
using Banking.Application.Feature1_Ledger;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;
using Banking.Infrastructure.Persistence;
using Banking.Infrastructure.Repositories;
using Banking.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Banking.Tests;

public class LedgerInvariantTests
{
    [Fact]
    public async Task SaveChangesAsync_Throws_WhenAttemptingToMutateImmutableLedgerEntry()
    {
        var options = new DbContextOptionsBuilder<BankDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new BankDbContext(options);
        var entry = new LedgerEntry
        {
            Id = Guid.NewGuid(),
            TransactionId = Guid.NewGuid(),
            AccountId = Guid.NewGuid(),
            Direction = EntryDirection.DEBIT,
            Amount = 5000,
            Currency = "PKR"
        };

        await db.LedgerEntries.AddAsync(entry);
        await db.SaveChangesAsync();

        entry.Amount = 9999;
        db.LedgerEntries.Update(entry);

        var ex = await Assert.ThrowsAsync<DomainException>(() => db.SaveChangesAsync());
        Assert.Equal("IMMUTABILITY_VIOLATION", ex.Code);
    }

    [Fact]
    public void ExternalTransfer_StateMachine_HandlesOutOfOrderSettlement_AndBlocksTerminalRollback()
    {
        var transfer = new ExternalTransfer
        {
            TransferId = Guid.NewGuid(),
            State = ExternalTransferState.FundsReserved
        };

        Assert.True(transfer.CanTransitionTo(ExternalTransferState.Settled));
        transfer.State = ExternalTransferState.Settled;

        Assert.True(transfer.CanTransitionTo(ExternalTransferState.Completed));
        transfer.State = ExternalTransferState.Completed;

        Assert.False(transfer.CanTransitionTo(ExternalTransferState.Submitted));
        Assert.False(transfer.CanTransitionTo(ExternalTransferState.Reversed));
    }

    [Fact]
    public async Task InternalTransfer_CreatesBalancedDoubleEntry_WithFeeSplit()
    {
        await using var db = TestDb.Create();
        var sender = SeedAccount(db, 10_000, 0);
        var receiver = SeedAccount(db, 1_000, 0);
        var fee = SeedAccount(db, 0, 0, AccountType.FEE_INCOME);
        await db.SaveChangesAsync();

        var sut = new InternalTransferService(new UnitOfWork(db));
        var result = await sut.ExecuteAsync(new InternalTransferRequest(
            "idem-1", sender.AccountId, receiver.AccountId, fee.AccountId, 2_000, 100, "PKR", "test"));

        var entries = await db.LedgerEntries.Where(e => e.TransactionId == result.TransactionId).ToListAsync();
        Assert.Equal(3, entries.Count);
        Assert.Equal(entries.Where(e => e.Direction == EntryDirection.DEBIT).Sum(e => e.Amount),
                     entries.Where(e => e.Direction == EntryDirection.CREDIT).Sum(e => e.Amount));

        var senderAfter = await db.Accounts.FindAsync(sender.AccountId);
        var receiverAfter = await db.Accounts.FindAsync(receiver.AccountId);
        var feeAfter = await db.Accounts.FindAsync(fee.AccountId);

        Assert.Equal(7_900, senderAfter!.LedgerBalance);
        Assert.Equal(3_000, receiverAfter!.LedgerBalance);
        Assert.Equal(100, feeAfter!.LedgerBalance);
    }

    [Fact]
    public async Task InternalTransfer_RejectsOverdraftBeyondLimit()
    {
        await using var db = TestDb.Create();
        var sender = SeedAccount(db, 1_000, 100);
        var receiver = SeedAccount(db, 0, 0);
        var fee = SeedAccount(db, 0, 0, AccountType.FEE_INCOME);
        await db.SaveChangesAsync();

        var sut = new InternalTransferService(new UnitOfWork(db));

        var ex = await Assert.ThrowsAsync<DomainException>(() => sut.ExecuteAsync(new InternalTransferRequest(
            "idem-od", sender.AccountId, receiver.AccountId, fee.AccountId, 1_050, 100, "PKR", "overdraft")));

        Assert.Equal("INSUFFICIENT_FUNDS", ex.Code);
    }

    [Fact]
    public async Task InternalTransfer_IdempotencyPayloadConflict_IsRejected()
    {
        await using var db = TestDb.Create();
        var sender = SeedAccount(db, 10_000, 0);
        var receiver = SeedAccount(db, 0, 0);
        var fee = SeedAccount(db, 0, 0, AccountType.FEE_INCOME);
        await db.SaveChangesAsync();

        var sut = new InternalTransferService(new UnitOfWork(db));
        var req1 = new InternalTransferRequest("idem-conflict", sender.AccountId, receiver.AccountId, fee.AccountId, 500, 0, "PKR", "first");
        var req2 = req1 with { AmountMinorUnits = 600 };

        await sut.ExecuteAsync(req1, CancellationToken.None);
        var ex = await Assert.ThrowsAsync<DomainException>(() => sut.ExecuteAsync(req2, CancellationToken.None));
        Assert.Equal("IDEMPOTENCY_PAYLOAD_MISMATCH", ex.Code);
    }

    private static Account SeedAccount(BankDbContext db, long balance, long overdraft, AccountType type = AccountType.CUSTOMER_DEPOSIT)
    {
        var account = new Account(Guid.NewGuid(), Guid.NewGuid(), type, "PKR", balance, overdraft);
        db.Accounts.Add(account);
        return account;
    }
}

internal static class TestDb
{
    public static BankDbContext Create()
    {
        var options = new DbContextOptionsBuilder<BankDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        return new BankDbContext(options);
    }
}
