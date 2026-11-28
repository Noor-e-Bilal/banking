using System.Text.Json;
using Banking.Application.Common;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;

namespace Banking.Application.Feature2_ExternalTransfers;

public sealed class ExternalTransferService(IUnitOfWork uow, IRailGatewayClient railClient)
{
    /// <summary>
    /// Step 1: Atomically reserves customer funds into Transit account AND inserts Transactional Outbox event.
    /// Eliminates dual-write crash loss.
    /// </summary>
    public async Task<ExternalTransferDto> InitiateAsync(InitiateExternalTransferCommand cmd, CancellationToken ct = default)
    {
        var requestHash = HashingHelper.Sha256Hex(
            $"{cmd.SenderAccountId}|{cmd.BeneficiaryIban}|{cmd.RailName}|{cmd.AmountMinorUnits}|{cmd.Currency}");

        await uow.BeginTransactionAsync(ct);
        try
        {
            var claimed = await uow.IdempotencyKeys.TryClaimAsync(cmd.IdempotencyKey, requestHash, ct);
            if (!claimed)
            {
                var existing = await uow.IdempotencyKeys.GetLockedAsync(cmd.IdempotencyKey, ct)!;
                existing!.EnsureMatchesHash(requestHash);
                if (existing.Status == IdempotencyStatus.Completed && existing.ResponseBody is not null)
                {
                    await uow.CommitAsync(ct);
                    return JsonSerializer.Deserialize<ExternalTransferDto>(existing.ResponseBody)!;
                }
                throw new DomainException("Duplicate external transfer request currently processing.");
            }

            var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                new[] { cmd.SenderAccountId, cmd.TransitAccountId }, ct);

            var sender = accounts[cmd.SenderAccountId];
            var transit = accounts[cmd.TransitAccountId];
            var currency = cmd.Currency.ToUpperInvariant();
            var amount = new Money(cmd.AmountMinorUnits, currency);

            // Reserve customer funds into Outbound Transit clearing account
            sender.Debit(amount);
            transit.Credit(amount);

            var journal = new JournalTransaction(
                Guid.NewGuid(), $"reserve-{cmd.IdempotencyKey}", "EXTERNAL_RESERVE",
                $"Reserve funds for {cmd.RailName} transfer to {cmd.BeneficiaryIban}");
            journal.AddEntry(sender.AccountId, EntryDirection.Debit, amount);
            journal.AddEntry(transit.AccountId, EntryDirection.Credit, amount);
            journal.ValidateBalanced();

            var endToEndId = $"E2E-{DateTime.UtcNow:yyyyMMdd}-{Guid.NewGuid():N}"[..28].ToUpperInvariant();
            var transfer = new ExternalTransfer(
                Guid.NewGuid(),
                endToEndId,
                cmd.SenderAccountId,
                cmd.TransitAccountId,
                cmd.SettlementAssetAccountId,
                cmd.BeneficiaryIban,
                cmd.RailName,
                cmd.AmountMinorUnits,
                currency);

            var outboxPayload = JsonSerializer.Serialize(new
            {
                transfer.TransferId,
                transfer.EndToEndId,
                transfer.RailName,
                transfer.BeneficiaryIban,
                transfer.AmountMinorUnits,
                transfer.Currency
            });

            var outboxEvent = new OutboxEvent(
                Guid.NewGuid(), "ExternalTransfer", transfer.TransferId, "SUBMIT_TO_RAIL", outboxPayload);

            uow.Accounts.Update(sender);
            uow.Accounts.Update(transit);
            await uow.Journals.AddAsync(journal, ct);
            await uow.LedgerEntries.AddRangeAsync(journal.Entries, ct);
            await uow.ExternalTransfers.AddAsync(transfer, ct);
            await uow.OutboxEvents.AddAsync(outboxEvent, ct);

            var dto = MapDto(transfer);
            var idem = await uow.IdempotencyKeys.GetLockedAsync(cmd.IdempotencyKey, ct);
            idem?.Complete(202, JsonSerializer.Serialize(dto));

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return dto;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Step 2: Outbox Relay Worker processor. Sends payment to rail and handles timeouts via UNKNOWN state (never blind-reversing).
    /// </summary>
    public async Task ProcessOutboxBatchAsync(int batchSize, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        List<OutboxEvent> pending;
        try
        {
            pending = await uow.OutboxEvents.ClaimPendingBatchAsync(batchSize, ct);
            await uow.CommitAsync(ct);
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }

        foreach (var evt in pending)
        {
            await ProcessSingleOutboxEventAsync(evt, ct);
        }
    }

    private async Task ProcessSingleOutboxEventAsync(OutboxEvent evt, CancellationToken ct)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var transfer = await uow.ExternalTransfers.GetLockedByIdAsync(evt.AggregateId, ct);
            if (transfer is null)
            {
                evt.MarkDispatched();
                uow.OutboxEvents.Update(evt);
                await uow.SaveChangesAsync(ct);
                await uow.CommitAsync(ct);
                return;
            }

            // Only submit if still in FundsReserved; if async webhook already settled it early, skip safely!
            if (transfer.State == ExternalTransferState.FundsReserved)
            {
                transfer.MarkSubmitted();
                uow.ExternalTransfers.Update(transfer);
                await uow.SaveChangesAsync(ct);
            }
            await uow.CommitAsync(ct);

            // External network call runs OUTSIDE open DB row locks
            var result = await railClient.SubmitPaymentAsync(
                transfer.RailName,
                transfer.EndToEndId,
                transfer.BeneficiaryIban,
                transfer.AmountMinorUnits,
                transfer.Currency,
                ct);

            await uow.BeginTransactionAsync(ct);
            var lockedTransfer = (await uow.ExternalTransfers.GetLockedByIdAsync(transfer.TransferId, ct))!;

            if (result.TimedOut)
            {
                // Bug 1 Fix: Never blindly reverse on timeout! Transition to UNKNOWN + exponential backoff inquiry.
                lockedTransfer.MarkUnknown();
                uow.ExternalTransfers.Update(lockedTransfer);
            }
            else if (result.ImmediatelySettled)
            {
                await SettleTransferInternalAsync(lockedTransfer, ct);
            }
            else if (result.Accepted)
            {
                lockedTransfer.MarkAccepted();
                uow.ExternalTransfers.Update(lockedTransfer);
            }
            else
            {
                await ReverseTransferInternalAsync(lockedTransfer, result.RejectionReason ?? "Rail rejected", ct);
            }

            evt.MarkDispatched();
            uow.OutboxEvents.Update(evt);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
        catch (Exception ex)
        {
            await uow.RollbackAsync(ct);
            await uow.BeginTransactionAsync(ct);
            evt.ScheduleRetry(ex.Message);
            uow.OutboxEvents.Update(evt);
            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
        }
    }

    /// <summary>
    /// Step 3: Idempotent Webhook Consumer using Inbox table + monotonic state machine.
    /// Safely handles duplicate webhooks and SETTLED arriving before ACCEPTED.
    /// </summary>
    public async Task HandleRailWebhookAsync(RailWebhookPayload webhook, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var isNew = await uow.RailInbox.TryRecordEventAsync(
                webhook.RailName, webhook.ExternalEventId, webhook.EventType, ct);

            if (!isNew)
            {
                // Duplicate webhook already processed
                await uow.CommitAsync(ct);
                return;
            }

            var transfer = await uow.ExternalTransfers.GetLockedByEndToEndIdAsync(webhook.EndToEndId, ct)
                ?? throw new DomainException($"Unknown EndToEndId: {webhook.EndToEndId}");

            switch (webhook.EventType.ToUpperInvariant())
            {
                case "ACCEPTED":
                    transfer.MarkAccepted(); // Safely no-ops if already SETTLED/COMPLETED
                    uow.ExternalTransfers.Update(transfer);
                    break;

                case "SETTLED":
                    await SettleTransferInternalAsync(transfer, ct);
                    break;

                case "REJECTED":
                    await ReverseTransferInternalAsync(transfer, webhook.FailureReason ?? "Rejected by rail", ct);
                    break;

                default:
                    throw new DomainException($"Unsupported webhook event type: {webhook.EventType}");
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

    /// <summary>
    /// Step 4: Status Inquiry Worker for UNKNOWN transfers using capped exponential backoff + jitter.
    /// </summary>
    public async Task RunStatusInquiriesAsync(int batchSize, CancellationToken ct = default)
    {
        var dueTransfers = await uow.ExternalTransfers.GetDueUnknownTransfersAsync(DateTimeOffset.UtcNow, batchSize, ct);
        foreach (var item in dueTransfers)
        {
            var status = await railClient.QueryStatusAsync(item.RailName, item.EndToEndId, ct);

            await uow.BeginTransactionAsync(ct);
            try
            {
                var locked = await uow.ExternalTransfers.GetLockedByIdAsync(item.TransferId, ct);
                if (locked is null || locked.State != ExternalTransferState.Unknown)
                {
                    await uow.CommitAsync(ct);
                    continue;
                }

                if (status.Status == "SETTLED")
                {
                    await SettleTransferInternalAsync(locked, ct);
                }
                else if (status.Status == "REJECTED")
                {
                    await ReverseTransferInternalAsync(locked, status.FailureReason ?? "Rejected on inquiry", ct);
                }
                else
                {
                    locked.RecordInquiryStillUnknown();
                    uow.ExternalTransfers.Update(locked);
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

    private async Task SettleTransferInternalAsync(ExternalTransfer transfer, CancellationToken ct)
    {
        if (transfer.State is ExternalTransferState.Settled or ExternalTransferState.Completed)
            return;

        transfer.MarkSettled();

        var accounts = await uow.Accounts.LockAccountsInOrderAsync(
            new[] { transfer.TransitAccountId, transfer.SettlementAssetAccountId }, ct);

        var transit = accounts[transfer.TransitAccountId];
        var settlementAsset = accounts[transfer.SettlementAssetAccountId];
        var amount = new Money(transfer.AmountMinorUnits, transfer.Currency);

        // Clear Transit liability against Central Bank Settlement asset
        transit.Debit(amount);
        settlementAsset.Debit(amount); // Asset decreases when cash leaves bank at central bank

        var journal = new JournalTransaction(
            Guid.NewGuid(), $"settle-{transfer.EndToEndId}", "EXTERNAL_SETTLEMENT",
            $"Settlement confirmed for {transfer.EndToEndId}");
        journal.AddEntry(transit.AccountId, EntryDirection.Debit, amount);
        journal.AddEntry(settlementAsset.AccountId, EntryDirection.Credit, amount);
        journal.ValidateBalanced();

        transfer.MarkCompleted();

        uow.Accounts.Update(transit);
        uow.Accounts.Update(settlementAsset);
        uow.ExternalTransfers.Update(transfer);
        await uow.Journals.AddAsync(journal, ct);
        await uow.LedgerEntries.AddRangeAsync(journal.Entries, ct);
    }

    private async Task ReverseTransferInternalAsync(ExternalTransfer transfer, string reason, CancellationToken ct)
    {
        if (transfer.State == ExternalTransferState.Reversed)
            return;

        transfer.MarkRejectedAndReversed(reason);

        var accounts = await uow.Accounts.LockAccountsInOrderAsync(
            new[] { transfer.SenderAccountId, transfer.TransitAccountId }, ct);

        var sender = accounts[transfer.SenderAccountId];
        var transit = accounts[transfer.TransitAccountId];
        var amount = new Money(transfer.AmountMinorUnits, transfer.Currency);

        // Append-only Reversal entry returning Transit funds to Customer Deposit
        transit.Debit(amount);
        sender.Credit(amount);

        var journal = new JournalTransaction(
            Guid.NewGuid(), $"reverse-{transfer.EndToEndId}", "REVERSAL",
            $"Reversal for {transfer.EndToEndId}: {reason}");
        journal.AddEntry(transit.AccountId, EntryDirection.Debit, amount);
        journal.AddEntry(sender.AccountId, EntryDirection.Credit, amount);
        journal.ValidateBalanced();

        uow.Accounts.Update(sender);
        uow.Accounts.Update(transit);
        uow.ExternalTransfers.Update(transfer);
        await uow.Journals.AddAsync(journal, ct);
        await uow.LedgerEntries.AddRangeAsync(journal.Entries, ct);
    }

    private static ExternalTransferDto MapDto(ExternalTransfer t) => new(
        t.TransferId, t.EndToEndId, t.State.ToString(), t.AmountMinorUnits, t.Currency, t.InquiryAttempts, t.NextInquiryAt);
}
