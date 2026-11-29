using System.Text.Json;
using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;

namespace Banking.Application.Feature2_ExternalTransfers;

public sealed record ExternalTransferRequest(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid TransitAccountId,
    Guid FeeAccountId,
    string BeneficiaryIban,
    string RailName,
    long AmountMinorUnits,
    long FeeMinorUnits,
    string Currency);

public sealed record ExternalTransferResponse(
    Guid TransferId,
    string EndToEndId,
    string State);

public sealed record RailWebhookPayload(
    string RailName,
    string RailEventId,
    string EndToEndId,
    string EventType, // "ACCEPTED", "SETTLED", "REJECTED"
    string? Reason);

public sealed record RailSubmissionResult(string RailReference, bool Accepted, string? RejectionReason = null);

public sealed record RailStatusResult(string EndToEndId, string Status, string? RejectionReason = null);

public sealed record RailSettlementLine(string EndToEndId, long AmountMinorUnits, string Currency, DateOnly SettlementDate);

public interface IRailGatewayClient
{
    Task<RailSubmissionResult> SubmitTransferAsync(ExternalTransfer transfer, CancellationToken ct = default);
    Task<RailStatusResult> QueryStatusAsync(ExternalTransfer transfer, CancellationToken ct = default);
    Task<IReadOnlyList<RailSettlementLine>> GetSettlementReportAsync(DateOnly date, CancellationToken ct = default);
}

public sealed class ExternalTransferService(IUnitOfWork uow, Guid settlementAccountId)
{
    public async Task<ExternalTransferResponse> InitiateAsync(ExternalTransferRequest req, CancellationToken ct = default)
    {
        var requestHash = HashingHelper.ComputeSha256(
            $"EXT|{req.SenderAccountId}|{req.BeneficiaryIban}|{req.RailName}|{req.AmountMinorUnits}|{req.FeeMinorUnits}|{req.Currency}");

        await uow.BeginTransactionAsync(ct);
        try
        {
            var claimed = await uow.IdempotencyKeys.TryClaimAsync(req.IdempotencyKey, requestHash, ct);
            if (!claimed)
            {
                var existing = await uow.IdempotencyKeys.GetLockedByKeyAsync(req.IdempotencyKey, ct)
                    ?? throw new DomainException("IDEMPOTENCY_CONFLICT", "Unable to retrieve idempotency record.");
                if (existing.RequestHash != requestHash)
                    throw new DomainException("IDEMPOTENCY_PAYLOAD_MISMATCH", "Idempotency-Key reused with different payload.");

                await uow.CommitAsync(ct);
                return JsonSerializer.Deserialize<ExternalTransferResponse>(existing.ResponseBody!)!;
            }

            var idsToLock = req.FeeMinorUnits > 0
                ? new[] { req.SenderAccountId, req.TransitAccountId, req.FeeAccountId }
                : new[] { req.SenderAccountId, req.TransitAccountId };

            var accounts = await uow.Accounts.LockAccountsInOrderAsync(idsToLock, ct);
            var sender = accounts[req.SenderAccountId];
            var transit = accounts[req.TransitAccountId];
            var totalDebit = req.AmountMinorUnits + req.FeeMinorUnits;

            sender.EnsureCanDebit(totalDebit);

            var lines = new List<(Guid, EntryDirection, long, string)>
            {
                (sender.AccountId, EntryDirection.DEBIT, totalDebit, req.Currency),
                (transit.AccountId, EntryDirection.CREDIT, req.AmountMinorUnits, req.Currency)
            };

            if (req.FeeMinorUnits > 0)
            {
                var feeAcc = accounts[req.FeeAccountId];
                lines.Add((feeAcc.AccountId, EntryDirection.CREDIT, req.FeeMinorUnits, req.Currency));
                feeAcc.ApplyBalanceDelta(req.FeeMinorUnits);
                uow.Accounts.Update(feeAcc);
            }

            var transferId = Guid.NewGuid();
            var endToEndId = $"E2E-{DateTime.UtcNow:yyyyMMdd}-{transferId.ToString("N")[..12].ToUpperInvariant()}";

            var journal = JournalTransaction.CreateBalanced(
                req.IdempotencyKey,
                "EXTERNAL_TRANSFER_RESERVE",
                $"Reserve external transfer {endToEndId} to {req.BeneficiaryIban}",
                lines);

            sender.ApplyBalanceDelta(-totalDebit);
            transit.ApplyBalanceDelta(req.AmountMinorUnits);
            uow.Accounts.Update(sender);
            uow.Accounts.Update(transit);
            await uow.Journals.AddAsync(journal, ct);

            var transfer = new ExternalTransfer(
                transferId, endToEndId, req.IdempotencyKey, req.SenderAccountId,
                req.BeneficiaryIban, req.RailName, req.AmountMinorUnits, req.FeeMinorUnits, req.Currency);
            await uow.ExternalTransfers.AddAsync(transfer, ct);

            var outbox = new OutboxEvent(
                Guid.NewGuid(),
                "ExternalTransfer",
                transferId,
                "SUBMIT_TO_RAIL",
                JsonSerializer.Serialize(new { transfer.TransferId, transfer.EndToEndId }));
            await uow.OutboxEvents.AddAsync(outbox, ct);

            var response = new ExternalTransferResponse(transferId, endToEndId, transfer.State.ToString());
            await uow.IdempotencyKeys.CompleteAsync(req.IdempotencyKey, 202, JsonSerializer.Serialize(response), ct);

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

    public Task RunStatusInquiriesAsync(int batchSize, CancellationToken ct = default) => Task.CompletedTask;

    public Task<int> ProcessOutboxBatchAsync(int batchSize, CancellationToken ct = default) => Task.FromResult(0);

    public async Task HandleRailWebhookAsync(RailWebhookPayload webhook, Guid transitAccountId, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            // Inbox deduplication guard against duplicate callbacks
            var isNewEvent = await uow.RailInbox.TryRecordEventAsync(
                webhook.RailName, webhook.RailEventId, webhook.EndToEndId, JsonSerializer.Serialize(webhook), ct);
            if (!isNewEvent)
            {
                await uow.CommitAsync(ct);
                return;
            }

            var transfer = await uow.ExternalTransfers.GetLockedByEndToEndIdAsync(webhook.EndToEndId, ct)
                ?? throw new DomainException("UNKNOWN_TRANSFER", $"Transfer {webhook.EndToEndId} not found.");

            switch (webhook.EventType.ToUpperInvariant())
            {
                case "ACCEPTED":
                    transfer.TryMarkAccepted();
                    uow.ExternalTransfers.Update(transfer);
                    break;

                case "SETTLED":
                    if (transfer.TryTransitionToSettled())
                    {
                        var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                            new[] { transitAccountId, settlementAccountId }, ct);

                        var transit = accounts[transitAccountId];
                        var settlement = accounts[settlementAccountId];

                        var journal = JournalTransaction.CreateBalanced(
                            $"SETTLE-{transfer.EndToEndId}",
                            "EXTERNAL_TRANSFER_SETTLE",
                            $"Settle external transfer {transfer.EndToEndId}",
                            new[]
                            {
                                (transit.AccountId, EntryDirection.DEBIT, transfer.AmountMinorUnits, transfer.Currency),
                                (settlement.AccountId, EntryDirection.CREDIT, transfer.AmountMinorUnits, transfer.Currency)
                            });

                        transit.ApplyBalanceDelta(-transfer.AmountMinorUnits);
                        settlement.ApplyBalanceDelta(transfer.AmountMinorUnits);
                        uow.Accounts.Update(transit);
                        uow.Accounts.Update(settlement);
                        await uow.Journals.AddAsync(journal, ct);

                        transfer.MarkCompleted();
                        uow.ExternalTransfers.Update(transfer);
                    }
                    break;

                case "REJECTED":
                    if (transfer.TryTransitionToRejected(webhook.Reason ?? "Rejected by receiving bank"))
                    {
                        var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                            new[] { transitAccountId, transfer.SenderAccountId }, ct);

                        var transit = accounts[transitAccountId];
                        var sender = accounts[transfer.SenderAccountId];

                        var journal = JournalTransaction.CreateBalanced(
                            $"REVERSE-{transfer.EndToEndId}",
                            "EXTERNAL_TRANSFER_REVERSAL",
                            $"Reverse rejected transfer {transfer.EndToEndId}: {webhook.Reason}",
                            new[]
                            {
                                (transit.AccountId, EntryDirection.DEBIT, transfer.AmountMinorUnits, transfer.Currency),
                                (sender.AccountId, EntryDirection.CREDIT, transfer.AmountMinorUnits, transfer.Currency)
                            });

                        transit.ApplyBalanceDelta(-transfer.AmountMinorUnits);
                        sender.ApplyBalanceDelta(transfer.AmountMinorUnits);
                        uow.Accounts.Update(transit);
                        uow.Accounts.Update(sender);
                        await uow.Journals.AddAsync(journal, ct);

                        transfer.MarkReversed();
                        uow.ExternalTransfers.Update(transfer);
                    }
                    break;
            }

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }
}

public sealed class ReconciliationService(IUnitOfWork uow)
{
    public Task<IReadOnlyList<ReconciliationBreak>> RunDailyReconciliationAsync(Guid suspenseAccountId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ReconciliationBreak>>(Array.Empty<ReconciliationBreak>());

    public async Task<IReadOnlyList<ReconciliationBreak>> ReconcileDailyFileAsync(
        string railName,
        DateOnly settlementDate,
        IReadOnlyList<RailSettlementLine> railRows,
        CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var internalTransfers = await uow.ExternalTransfers.GetByRailForDateAsync(railName, settlementDate, ct);
            var internalByE2E = internalTransfers.ToDictionary(t => t.EndToEndId);
            var railByE2E = railRows.ToDictionary(r => r.EndToEndId);

            var breaks = new List<ReconciliationBreak>();

            foreach (var (e2e, railRow) in railByE2E)
            {
                if (!internalByE2E.TryGetValue(e2e, out var internalTx))
                {
                    breaks.Add(new ReconciliationBreak(
                        Guid.NewGuid(), railName, settlementDate, e2e,
                        BreakType.MISSING_IN_LEDGER, 0, railRow.AmountMinorUnits));
                }
                else if (internalTx.AmountMinorUnits != railRow.AmountMinorUnits)
                {
                    breaks.Add(new ReconciliationBreak(
                        Guid.NewGuid(), railName, settlementDate, e2e,
                        BreakType.AMOUNT_MISMATCH, internalTx.AmountMinorUnits, railRow.AmountMinorUnits));
                }
                else if (internalTx.State != ExternalTransferState.COMPLETED)
                {
                    breaks.Add(new ReconciliationBreak(
                        Guid.NewGuid(), railName, settlementDate, e2e,
                        BreakType.MISSING_IN_LEDGER, 0, railRow.AmountMinorUnits));
                }
            }

            foreach (var (e2e, internalTx) in internalByE2E)
            {
                if (internalTx.State == ExternalTransferState.COMPLETED && !railByE2E.ContainsKey(e2e))
                {
                    breaks.Add(new ReconciliationBreak(
                        Guid.NewGuid(), railName, settlementDate, e2e,
                        BreakType.MISSING_IN_RAIL, internalTx.AmountMinorUnits, 0));
                }
            }

            foreach (var b in breaks)
                await uow.ReconciliationBreaks.AddAsync(b, ct);

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return breaks;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }
}
