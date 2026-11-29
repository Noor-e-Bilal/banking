using System.Text.Json;
using Banking.Application.Common;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Banking.Domain.Feature1_Ledger;
using Banking.Domain.Feature2_ExternalTransfers;
using Banking.Domain.Feature3_DeviceAuth;

namespace Banking.Application.Feature2_ExternalTransfers;

public sealed record ExternalTransferRequest(
    string IdempotencyKey,
    Guid SenderAccountId,
    Guid TransitAccountId,
    Guid SettlementAccountId,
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

public sealed class ExternalTransferService(IUnitOfWork uow, ICryptoVerifier crypto, IRailGatewayClient railClient, Guid settlementAccountId)
{
    public async Task<ExternalTransferResponse> InitiateAsync(
        ExternalTransferRequest req,
        string? deviceId = null,
        string? stepUpNonce = null,
        string? stepUpSignature = null,
        CancellationToken ct = default)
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

            if (!string.IsNullOrWhiteSpace(deviceId) && !string.IsNullOrWhiteSpace(stepUpNonce) && !string.IsNullOrWhiteSpace(stepUpSignature))
            {
                var canonicalPayload = $"action=EXTERNAL_TRANSFER;beneficiary={req.BeneficiaryIban};amount={req.AmountMinorUnits};currency={req.Currency.ToUpperInvariant()};nonce={stepUpNonce}";
                await VerifyAndConsumeStepUpAsync(deviceId!, stepUpNonce!, canonicalPayload, stepUpSignature!, ct);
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
                req.BeneficiaryIban, req.RailName, req.AmountMinorUnits, req.FeeMinorUnits, req.Currency)
            {
                TransitAccountId = req.TransitAccountId,
                SettlementAccountId = req.SettlementAccountId != Guid.Empty ? req.SettlementAccountId : settlementAccountId
            };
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

    public async Task RunStatusInquiriesAsync(int batchSize, CancellationToken ct = default)
    {
        await uow.BeginTransactionAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var due = await uow.ExternalTransfers.ClaimDueUnknownForInquiryAsync(batchSize, now, ct);
            foreach (var transfer in due)
            {
                var status = await railClient.QueryStatusAsync(transfer, ct);

            if (string.Equals(status.Status, "SETTLED", StringComparison.OrdinalIgnoreCase)
                && transfer.TryTransitionToSettled())
            {
                var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                    new[] { transfer.TransitAccountId, transfer.SettlementAccountId }, ct);
                var transit = accounts[transfer.TransitAccountId];
                var settlement = accounts[transfer.SettlementAccountId];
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
                await uow.Journals.AddAsync(journal, ct);
                uow.Accounts.Update(transit);
                uow.Accounts.Update(settlement);
                transfer.MarkCompleted();
                uow.ExternalTransfers.Update(transfer);
            }
            else if (string.Equals(status.Status, "REJECTED", StringComparison.OrdinalIgnoreCase))
            {
                if (transfer.TryTransitionToRejected(status.RejectionReason ?? "Rejected by receiving bank"))
                {
                    var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                        new[] { transfer.TransitAccountId, transfer.SenderAccountId }, ct);
                    var transit = accounts[transfer.TransitAccountId];
                    var sender = accounts[transfer.SenderAccountId];
                    var journal = JournalTransaction.CreateBalanced(
                        $"REVERSE-{transfer.EndToEndId}",
                        "EXTERNAL_TRANSFER_REVERSAL",
                        $"Reverse rejected transfer {transfer.EndToEndId}: {status.RejectionReason}",
                        new[]
                        {
                            (transit.AccountId, EntryDirection.DEBIT, transfer.AmountMinorUnits, transfer.Currency),
                            (sender.AccountId, EntryDirection.CREDIT, transfer.AmountMinorUnits, transfer.Currency)
                        });
                    transit.ApplyBalanceDelta(-transfer.AmountMinorUnits);
                    sender.ApplyBalanceDelta(transfer.AmountMinorUnits);
                    await uow.Journals.AddAsync(journal, ct);
                    uow.Accounts.Update(transit);
                    uow.Accounts.Update(sender);
                    transfer.MarkReversed();
                }
                uow.ExternalTransfers.Update(transfer);
            }
            else
            {
                transfer.MarkUnknownWithBackoff(DateTimeOffset.UtcNow, Random.Shared.Next(1, 5));
                uow.ExternalTransfers.Update(transfer);
            }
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

    public async Task<int> ProcessOutboxBatchAsync(int batchSize, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var batch = await uow.OutboxEvents.ClaimPendingBatchAsync(batchSize, now, ct);

        await uow.BeginTransactionAsync(ct);
        try
        {
        foreach (var evt in batch)
        {
            if (!string.Equals(evt.EventType, "SUBMIT_TO_RAIL", StringComparison.OrdinalIgnoreCase))
            {
                await uow.OutboxEvents.MarkPublishedAsync(evt.OutboxId, ct);
                continue;
            }

            var transfer = await uow.ExternalTransfers.GetLockedByIdAsync(evt.AggregateId, ct)
                ?? throw new DomainException("UNKNOWN_TRANSFER", "Outbox aggregate not found.");

            transfer.MarkSubmitted();
            var result = await railClient.SubmitTransferAsync(transfer, ct);

            if (result.Accepted)
            {
                transfer.TryMarkAccepted();
                uow.ExternalTransfers.Update(transfer);
            }
            else if (string.Equals(result.RejectionReason, "TIMEOUT_UNKNOWN", StringComparison.OrdinalIgnoreCase))
            {
                transfer.MarkUnknownWithBackoff(DateTimeOffset.UtcNow, Random.Shared.Next(1, 5));
                uow.ExternalTransfers.Update(transfer);
            }
            else
            {
                if (transfer.TryTransitionToRejected(result.RejectionReason ?? "Rejected by receiving rail"))
                {
                    var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                        new[] { transfer.TransitAccountId, transfer.SenderAccountId }, ct);
                    var transit = accounts[transfer.TransitAccountId];
                    var sender = accounts[transfer.SenderAccountId];
                    var journal = JournalTransaction.CreateBalanced(
                        $"REVERSE-{transfer.EndToEndId}",
                        "EXTERNAL_TRANSFER_REVERSAL",
                        $"Reverse rejected transfer {transfer.EndToEndId}: {result.RejectionReason}",
                        new[]
                        {
                            (transit.AccountId, EntryDirection.DEBIT, transfer.AmountMinorUnits, transfer.Currency),
                            (sender.AccountId, EntryDirection.CREDIT, transfer.AmountMinorUnits, transfer.Currency)
                        });
                    transit.ApplyBalanceDelta(-transfer.AmountMinorUnits);
                    sender.ApplyBalanceDelta(transfer.AmountMinorUnits);
                    await uow.Journals.AddAsync(journal, ct);
                    uow.Accounts.Update(transit);
                    uow.Accounts.Update(sender);
                    transfer.MarkReversed();
                }
                uow.ExternalTransfers.Update(transfer);
            }

            await uow.OutboxEvents.MarkPublishedAsync(evt.OutboxId, ct);
        }

            await uow.SaveChangesAsync(ct);
            await uow.CommitAsync(ct);
            return batch.Count;
        }
        catch
        {
            await uow.RollbackAsync(ct);
            throw;
        }
    }

    private async Task VerifyAndConsumeStepUpAsync(
        string deviceId,
        string nonce,
        string canonicalPayload,
        string signatureBase64,
        CancellationToken ct = default)
    {
        var device = await uow.Devices.GetByDeviceIdAsync(deviceId, ct)
            ?? throw new DomainException("DEVICE_NOT_FOUND", "Unknown device.");

        var challenge = await uow.StepUpChallenges.GetLockedByNonceAsync(nonce, ct)
            ?? throw new DomainException("INVALID_STEP_UP_NONCE", "Step-up challenge not found.");

        var recomputedHash = HashingHelper.ComputeSha256(canonicalPayload);
        if (!string.Equals(challenge.ExpectedPayloadHash, recomputedHash, StringComparison.Ordinal))
            throw new DomainException("STEP_UP_PAYLOAD_TAMPERED", "Step-up signature does not match transaction parameters.");

        if (!crypto.VerifyEcdsaP256Signature(device.PublicKeyPem, canonicalPayload, signatureBase64))
            throw new DomainException("INVALID_STEP_UP_SIGNATURE", "Hardware signature verification failed.");

        challenge.Consume(DateTimeOffset.UtcNow);
        uow.StepUpChallenges.Update(challenge);
    }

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
                            new[] { (transfer.TransitAccountId != Guid.Empty ? transfer.TransitAccountId : transitAccountId), transfer.SettlementAccountId != Guid.Empty ? transfer.SettlementAccountId : settlementAccountId }, ct);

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
                            new[] { (transfer.TransitAccountId != Guid.Empty ? transfer.TransitAccountId : transitAccountId), transfer.SenderAccountId }, ct);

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

public sealed class ReconciliationService(IUnitOfWork uow, IRailGatewayClient railClient)
{
    public async Task<IReadOnlyList<ReconciliationBreak>> RunDailyReconciliationAsync(Guid suspenseAccountId, CancellationToken ct = default)
    {
        var settlementDate = DateOnly.FromDateTime(DateTime.UtcNow);
        var railRows = await railClient.GetSettlementReportAsync(settlementDate, ct);
        return await ReconcileDailyFileAsync("RAIL", settlementDate, railRows, ct);
    }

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
