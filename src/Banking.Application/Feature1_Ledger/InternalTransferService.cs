using System.Text.Json;
using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;

namespace Banking.Application.Feature1_Ledger;

public sealed class InternalTransferService(IUnitOfWork uow)
{
    public async Task<InternalTransferResult> ExecuteAsync(InternalTransferCommand cmd, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd.IdempotencyKey))
            throw new DomainException("Idempotency-Key header is required.");
        if (cmd.AmountMinorUnits <= 0 || cmd.FeeMinorUnits < 0)
            throw new DomainException("Amount must be positive and fee cannot be negative.");
        if (cmd.SenderAccountId == cmd.ReceiverAccountId)
            throw new DomainException("Sender and receiver accounts must differ.");

        var requestHash = HashingHelper.Sha256Hex(
            $"{cmd.SenderAccountId}|{cmd.ReceiverAccountId}|{cmd.FeeAccountId}|{cmd.AmountMinorUnits}|{cmd.FeeMinorUnits}|{cmd.Currency.ToUpperInvariant()}");

        await uow.BeginTransactionAsync(ct);
        try
        {
            // 1. Atomic Idempotency Gate (handles 100x concurrent identical retries)
            var claimed = await uow.IdempotencyKeys.TryClaimAsync(cmd.IdempotencyKey, requestHash, ct);
            if (!claimed)
            {
                var existing = await uow.IdempotencyKeys.GetLockedAsync(cmd.IdempotencyKey, ct)
                    ?? throw new DomainException("Idempotency record missing after conflict.");

                existing.EnsureMatchesHash(requestHash);
                if (existing.Status == IdempotencyStatus.Completed && existing.ResponseBody is not null)
                {
                    await uow.CommitAsync(ct);
                    return JsonSerializer.Deserialize<InternalTransferResult>(existing.ResponseBody)!;
                }
                throw new DomainException("Concurrent request with same Idempotency-Key still in progress.");
            }

            // 2. Deterministic Lock Ordering across ALL accounts (User + Counterparty + FeeAccount)
            // Fixes SQLSTATE 40P01 AB-BA & Fee-Sweep deadlocks
            var idsToLock = cmd.FeeMinorUnits > 0
                ? new[] { cmd.SenderAccountId, cmd.ReceiverAccountId, cmd.FeeAccountId }
                : new[] { cmd.SenderAccountId, cmd.ReceiverAccountId };

            var accounts = await uow.Accounts.LockAccountsInOrderAsync(idsToLock, ct);

            var sender = accounts[cmd.SenderAccountId];
            var receiver = accounts[cmd.ReceiverAccountId];
            var currency = cmd.Currency.ToUpperInvariant();

            var totalDebit = new Money(cmd.AmountMinorUnits + cmd.FeeMinorUnits, currency);
            var transferAmount = new Money(cmd.AmountMinorUnits, currency);

            sender.Debit(totalDebit);
            receiver.Credit(transferAmount);

            var journal = new JournalTransaction(
                Guid.NewGuid(), cmd.IdempotencyKey, "INTERNAL_TRANSFER", cmd.Narrative);

            journal.AddEntry(sender.AccountId, EntryDirection.Debit, totalDebit);
            journal.AddEntry(receiver.AccountId, EntryDirection.Credit, transferAmount);

            if (cmd.FeeMinorUnits > 0)
            {
                var feeAccount = accounts[cmd.FeeAccountId];
                var feeAmount = new Money(cmd.FeeMinorUnits, currency);
                feeAccount.Credit(feeAmount);
                journal.AddEntry(feeAccount.AccountId, EntryDirection.Credit, feeAmount);
                uow.Accounts.Update(feeAccount);
            }

            // Enforces SUM(DEBIT) == SUM(CREDIT) before persisting
            journal.ValidateBalanced();

            uow.Accounts.Update(sender);
            uow.Accounts.Update(receiver);
            await uow.Journals.AddAsync(journal, ct);
            await uow.LedgerEntries.AddRangeAsync(journal.Entries, ct);

            var result = new InternalTransferResult(
                journal.TransactionId,
                "COMPLETED",
                sender.LedgerBalance,
                sender.AvailableBalance);

            var idemRecord = await uow.IdempotencyKeys.GetLockedAsync(cmd.IdempotencyKey, ct);
            idemRecord?.Complete(200, JsonSerializer.Serialize(result));

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return result;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }
}
