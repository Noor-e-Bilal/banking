using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Infrastructure.Persistence;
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

        // Attempt to mutate an append-only ledger entry
        entry.Amount = 9999;
        db.LedgerEntries.Update(entry);

        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public void ExternalTransfer_StateMachine_HandlesOutOfOrderSettlement_AndBlocksTerminalRollback()
    {
        var transfer = new ExternalTransfer
        {
            TransferId = Guid.NewGuid(),
            State = ExternalTransferState.FundsReserved
        };

        // Out-of-order SETTLED webhook arrives before SUBMITTED finishes
        Assert.True(transfer.CanTransitionTo(ExternalTransferState.Settled));
        transfer.State = ExternalTransferState.Settled;

        Assert.True(transfer.CanTransitionTo(ExternalTransferState.Completed));
        transfer.State = ExternalTransferState.Completed;

        // Terminal state cannot revert back
        Assert.False(transfer.CanTransitionTo(ExternalTransferState.Submitted));
        Assert.False(transfer.CanTransitionTo(ExternalTransferState.Reversed));
    }
}
