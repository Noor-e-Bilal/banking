using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Banking.Application.Abstractions;
using Banking.Domain.Entities;

namespace Banking.Application.Services;

public sealed record InternalTransferCommand(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid ReceiverAccountId,
    Guid FeeAccountId,
    long AmountMinorUnits,
    long FeeMinorUnits,
    string Currency,
    string Narrative);

public sealed record InternalTransferResponse(Guid TransactionId, string Status, long SenderAvailableBalance);

public sealed class InternalTransferService(IUnitOfWork uow)
{
    public async Task<InternalTransferResponse> ExecuteAsync(InternalTransferCommand cmd, CancellationToken ct = default)
    {
        if (cmd.AmountMinorUnits <= 0 || cmd.FeeMinorUnits < 0)
            throw new ArgumentException("Invalid transfer or fee amount.");
        if (cmd.SenderAccountId == cmd.ReceiverAccountId)
            throw new ArgumentException("Cannot transfer to the same account.");

        var requestHash = ComputeSha256($"{cmd.SenderAccountId}|{cmd.ReceiverAccountId}|{cmd.AmountMinorUnits}|{cmd.FeeMinorUnits}|{cmd.Currency}");

        await uow.BeginTransactionAsync(ct);
        try
        {
            // 1. Deterministic lock ordering prevents 40P01 AB-BA and Fee-Sweep deadlocks
            var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                new[] { cmd.SenderAccountId, cmd.ReceiverAccountId, cmd.FeeAccountId }, ct);

            var sender = accounts[cmd.SenderAccountId];
            var receiver = accounts[cmd.ReceiverAccountId];
            var feeAccount = accounts[cmd.FeeAccountId];

            if (sender.Currency != cmd.Currency || receiver.Currency != cmd.Currency)
                throw new InvalidOperationException("Currency mismatch across accounts.");

            var totalDebit = cmd.AmountMinorUnits + cmd.FeeMinorUnits;
            sender.EnsureCanDebit(totalDebit);

            // 2. Append-only Double-Entry Journal (Debits == Credits)
            var txId = Guid.NewGuid();
            var journal = new JournalTransaction
            {
                Id = txId,
                IdempotencyKey = cmd.IdempotencyKey,
                ReferenceType = "INTERNAL_TRANSFER",
                Narrative = cmd.Narrative
            };

            var entries = new List<LedgerEntry>
            {
                new() { Id = Guid.NewGuid(), TransactionId = txId, AccountId = sender.AccountId, Direction = "DEBIT", Amount = totalDebit, Currency = cmd.Currency },
                new() { Id = Guid.NewGuid(), TransactionId = txId, AccountId = receiver.AccountId, Direction = "CREDIT", Amount = cmd.AmountMinorUnits, Currency = cmd.Currency }
            };

            if (cmd.FeeMinorUnits > 0)
            {
                entries.Add(new LedgerEntry
                {
                    Id = Guid.NewGuid(),
                    TransactionId = txId,
                    AccountId = feeAccount.AccountId,
                    Direction = "CREDIT",
                    Amount = cmd.FeeMinorUnits,
                    Currency = cmd.Currency
                });
            }

            await uow.Journals.AddAsync(journal, ct);
            await uow.LedgerEntries.AddRangeAsync(entries, ct);

            // 3. Update Materialized Running Balances in same ACID UoW transaction
            sender.LedgerBalance -= totalDebit;
            sender.UpdatedAt = DateTimeOffset.UtcNow;
            receiver.LedgerBalance += cmd.AmountMinorUnits;
            receiver.UpdatedAt = DateTimeOffset.UtcNow;

            if (cmd.FeeMinorUnits > 0)
            {
                feeAccount.LedgerBalance += cmd.FeeMinorUnits;
                feeAccount.UpdatedAt = DateTimeOffset.UtcNow;
            }

            var response = new InternalTransferResponse(txId, "COMPLETED", sender.AvailableBalance);
            await uow.IdempotencyRecords.AddAsync(new IdempotencyRecord
            {
                IdempotencyKey = cmd.IdempotencyKey,
                RequestHash = requestHash,
                Status = "COMPLETED",
                ResponseCode = 200,
                ResponseBody = JsonSerializer.Serialize(response)
            }, ct);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return response;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private static string ComputeSha256(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
}
