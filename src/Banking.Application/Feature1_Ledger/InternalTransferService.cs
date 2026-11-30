using System.Text.Json;
using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;

namespace Banking.Application.Feature1_Ledger;

public sealed record InternalTransferRequest(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid ReceiverAccountId,
    Guid FeeAccountId,
    long AmountMinorUnits,
    long FeeMinorUnits,
    string Currency,
    string Narrative);

public sealed record InternalTransferResponse(
    Guid TransactionId,
    string Status,
    long SenderAvailableBalance);

public sealed class InternalTransferService(IUnitOfWork uow)
{
    public async Task<InternalTransferResponse> ExecuteAsync(InternalTransferRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.IdempotencyKey))
            throw new DomainException("MISSING_IDEMPOTENCY_KEY", "Idempotency-Key header is required.");
        if (req.AmountMinorUnits <= 0 || req.FeeMinorUnits < 0)
            throw new DomainException("INVALID_AMOUNT", "Transfer amount must be > 0 and fee >= 0.");
        if (req.SenderAccountId == req.ReceiverAccountId)
            throw new DomainException("SELF_TRANSFER_FORBIDDEN", "Sender and receiver accounts must differ.");

        var requestHash = HashingHelper.ComputeSha256(
            $"{req.SenderAccountId}|{req.ReceiverAccountId}|{req.FeeAccountId}|{req.AmountMinorUnits}|{req.FeeMinorUnits}|{req.Currency.ToUpperInvariant()}");

        await uow.BeginTransactionAsync(ct);
        try
        {
            var claimed = await uow.IdempotencyKeys.TryClaimAsync(req.IdempotencyKey, requestHash, ct);
            if (!claimed) // if exist in db 
            {
                var existing = await uow.IdempotencyKeys.GetLockedAsync(req.IdempotencyKey, ct)
                    ?? throw new DomainException("IDEMPOTENCY_CONFLICT", "Unable to retrieve idempotency record.");

                if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
                    throw new DomainException("IDEMPOTENCY_PAYLOAD_MISMATCH", "Idempotency-Key reused with different payload.");

                await uow.CommitAsync(ct);
                return JsonSerializer.Deserialize<InternalTransferResponse>(existing.ResponseBody!)!;
            }

            // Deterministic lock ordering across ALL participating accounts (prevents 40P01 deadlocks)
            var idsToLock = req.FeeMinorUnits > 0
                ? new[] { req.SenderAccountId, req.ReceiverAccountId, req.FeeAccountId }
                : new[] { req.SenderAccountId, req.ReceiverAccountId };

            var accounts = await uow.Accounts.LockAccountsInOrderAsync(idsToLock, ct);

            var sender = accounts[req.SenderAccountId];
            var receiver = accounts[req.ReceiverAccountId];
            var totalDebit = req.AmountMinorUnits + req.FeeMinorUnits;

            if (!string.Equals(sender.Currency, req.Currency, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(receiver.Currency, req.Currency, StringComparison.OrdinalIgnoreCase))
            {
                throw new DomainException("CURRENCY_MISMATCH", "Account currencies do not match transfer currency.");
            }

            sender.EnsureCanDebit(totalDebit);
            if (receiver.Status != AccountStatus.ACTIVE)
                throw new DomainException("RECEIVER_INACTIVE", "Receiver account is not active.");

            var lines = new List<(Guid AccountId, EntryDirection Direction, long Amount, string Currency)>
            {
                (sender.AccountId, EntryDirection.DEBIT, totalDebit, req.Currency),
                (receiver.AccountId, EntryDirection.CREDIT, req.AmountMinorUnits, req.Currency)
            };

            if (req.FeeMinorUnits > 0)
            {
                var feeAcc = accounts[req.FeeAccountId];
                lines.Add((feeAcc.AccountId, EntryDirection.CREDIT, req.FeeMinorUnits, req.Currency));
                feeAcc.ApplyBalanceDelta(req.FeeMinorUnits);
                uow.Accounts.Update(feeAcc);
            }

            var journal = JournalTransaction.CreateBalanced(
                req.IdempotencyKey,
                "INTERNAL_TRANSFER",
                req.Narrative,
                lines);

            sender.ApplyBalanceDelta(-totalDebit);
            receiver.ApplyBalanceDelta(req.AmountMinorUnits);

            uow.Accounts.Update(sender);
            uow.Accounts.Update(receiver);
            await uow.Journals.AddAsync(journal, ct);

            var response = new InternalTransferResponse(journal.TransactionId, "COMPLETED", sender.AvailableBalance);
            await uow.IdempotencyKeys.CompleteAsync(req.IdempotencyKey, 200, JsonSerializer.Serialize(response), ct);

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
}

public sealed class LedgerQueryService(IUnitOfWork uow) : IImmutableService<LedgerEntry>
{
    public Task<LedgerEntry?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        uow.LedgerEntries.GetByIdAsync(id, ct);

    public Task<IReadOnlyList<LedgerEntry>> GetAccountStatementAsync(Guid accountId, int limit = 50, CancellationToken ct = default) =>
        uow.LedgerQueries.GetEntriesByAccountAsync(accountId, limit, ct);
}
