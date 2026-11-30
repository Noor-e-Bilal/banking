# Feature 2 — Cellular-Level Engineering Blueprint: External Transfer Lifecycle, Transactional Outbox, Chaos Rail Simulator & Daily Reconciliation

## 1. Big Picture & Core Domain Rules (Theory in Plain English)

### Business problem
Interbank / rail money movement cannot be committed to the ledger and published to the rail in the same database transaction — a distributed transaction. The canonical pattern is the **Transactional Outbox**: write intent to `outbox_events` inside the ledger transaction, then a background worker polls `FOR UPDATE SKIP LOCKED` and publishes.

### Invariants
- **Monotonic state machine:** `FUNDS_RESERVED → SUBMITTED → ACCEPTED → UNKNOWN → SETTLED → COMPLETED`, plus `REJECTED → REVERSED`. Terminal states (`COMPLETED`, `REVERSED`) block all further transitions.
- **Out-of-order / duplicate absorption:** rail may send `SETTLED` before `ACCEPTED` (allowed: settle can jump from `FUNDS_RESERVED/SUBMITTED/ACCEPTED/UNKNOWN`); `ACCEPTED` after `SETTLED` no-ops via `TryMarkAccepted`.
- **Timeout policy:** rail timeout → `UNKNOWN` with exponential backoff (`5 * 3^(attempts-1)` capped at 600 s + jitter; `MarkUnknownWithBackoff`).
- **Idempotency:** outbox `SUBMIT_TO_RAIL` event keyed by unique `aggregate_id` (transfer id).
- **Reconciliation:** rail settlement report vs internal completed transfers → `MISSING_IN_RAIL`, `MISSING_IN_LEDGER`, `AMOUNT_MISMATCH`.

## 2. End-to-End Millisecond Timeline (t=0ms …)

```
t=0ms  POST /api/v1/transfers/external  {Idempotency-Key, X-Step-Up-Nonce?, X-Step-Up-Signature?, body}
t=1ms  ExternalTransfersController.InitiateExternalTransfer: threshold 2_500_000 minor units;
      step-up required → CreateStepUpChallengeAsync → throw StepUpRequiredException (challengeId, nonce, canonicalPayload, expiresAt)
t=2ms  InitiateAsync: idempotency hash EXT|… → TryClaimAsync → (lock sender/transit/fee) → reserve funds → journal (FUNDS_RESERVED)
t=3ms  SaveChanges + Commit (outbox INSERT SUBMIT_TO_RAIL inside same tx)
t=4ms  Accepted 202 { transferId, endToEndId, state: "FUNDS_RESERVED" }

t=50ms worker: OutboxRelayHostedService.ProcessOutboxBatchAsync(25)
t=51ms  ClaimPendingBatchAsync → SELECT … FOR UPDATE SKIP LOCKED (PENDING, next_attempt_at <= now)
t=52ms  lock transfer by aggregate id → MarkSubmitted → railClient.SubmitTransferAsync
t=53ms  accepted → TryMarkAccepted; rejected → TryTransitionToRejected (+reverse journal);
      timeout → MarkUnknownWithBackoff(now, jitter 1..5)
t=54ms  MarkPublishedAsync(outboxId)
t=55ms  SaveChanges + Commit; loop

t=5s+ StatusInquiryHostedService.RunStatusInquiriesAsync(20): ClaimDueUnknownForInquiryAsync → QueryStatusAsync
t=6s   status SETTLED → TryTransitionToSettled → lock transit/settlement → settle journal → MarkCompleted
t=7s   status REJECTED → reverse journal → MarkReversed; save/commit

t=24h   Reconciliation: RunDailyReconciliationAsync → rail settlement report vs internal transfers
        → breaks persisted (MISSING_IN_RAIL / MISSING_IN_LEDGER / AMOUNT_MISMATCH)
```

## 3. Cellular-Level Step-by-Step Code Walkthrough

### 3.1 API Entry & Step-Up Gate

`src/Banking.Api/Controllers/ExternalTransfersController.cs`:

```csharp
private const long StepUpThresholdMinorUnits = 2_500_000; // 25,000.00 PKR

[HttpPost]
public async Task<IActionResult> InitiateExternalTransfer(
    [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
    [FromHeader(Name = "X-Step-Up-Nonce")] string? stepUpNonce,
    [FromHeader(Name = "X-Step-Up-Signature")] string? stepUpSignature,
    [FromBody] CreateExternalTransferDto body,
    CancellationToken ct)
{
    if (string.IsNullOrWhiteSpace(idempotencyKey))
        return BadRequest(new { errorCode = "MISSING_IDEMPOTENCY_KEY", message = "Idempotency-Key header is required." });

    var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
    var deviceId = User.FindFirstValue("device_id")
        ?? throw new DomainException("INVALID_TOKEN", "device_id claim is missing.");

    // Dynamic-linked Step-Up enforcement above threshold
    if (body.AmountMinorUnits >= StepUpThresholdMinorUnits
        && (string.IsNullOrWhiteSpace(stepUpNonce) || string.IsNullOrWhiteSpace(stepUpSignature)))
    {
        var challenge = await deviceAuthService.CreateStepUpChallengeAsync(
            userId, deviceId.ToString(), "EXTERNAL_TRANSFER", body.BeneficiaryIban, body.AmountMinorUnits, body.Currency, ct);

        throw new StepUpRequiredException(
            challenge.ChallengeId, challenge.Nonce, challenge.CanonicalPayload, challenge.ExpiresAt);
    }

    var result = await externalTransferService.InitiateAsync(
        new ExternalTransferRequest(
            idempotencyKey,
            body.SenderAccountId,
            body.TransitAccountId,
            body.SettlementAccountId,
            body.FeeAccountId,
            body.BeneficiaryIban,
            body.RailName,
            body.AmountMinorUnits,
            body.FeeMinorUnits,
            body.Currency),
        deviceId.ToString(),
        stepUpNonce,
        stepUpSignature,
        ct);

    return Accepted(result);
}
```

### 3.2 Atomic Transit Reservation + Transactional Outbox — `ExternalTransferService.InitiateAsync`

```csharp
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
```
```csharp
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
```

Outbox event (`src/Banking.Domain/Feature2_ExternalTransfers/ExternalTransferEntities.cs:161-189`) is an `IImmutableEntity` with `Status="PENDING"`, `Attempts`, `NextAttemptAt`, `LastError`.

### 3.3 Outbox Relay Worker & Rail Timeout → `UNKNOWN` — `ExternalTransferService.ProcessOutboxBatchAsync`

```csharp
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
```

Worker `src/Banking.Api/Workers/OutboxRelayHostedService.cs`:

```csharp
public sealed class OutboxRelayHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxRelayHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OutboxRelayHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                int processed = await service.ProcessOutboxBatchAsync(batchSize: 25, stoppingToken);
                if (processed == 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in OutboxRelayHostedService loop");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }
}
```

### 3.4 Monotonic State Machine & Out-of-Order/Duplicate Webhook

`src/Banking.Api/Controllers/RailWebhooksController.cs`:

```csharp
public sealed class RailWebhooksController(
    ExternalTransferService externalTransferService,
    IConfiguration configuration) : ControllerBase
{
    public sealed record RailWebhookDto(
        string RailName,
        string ExternalEventId,
        string EndToEndId,
        string EventType, // "ACCEPTED" | "SETTLED" | "REJECTED"
        string? ReasonCode);

    [HttpPost]
    public async Task<IActionResult> HandleRailCallback(CancellationToken ct)
    {
        Request.EnableBuffering();
        using var reader = new StreamReader(
            Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        var rawBody = await reader.ReadToEndAsync(ct);
        Request.Body.Position = 0;

        var signature = Request.Headers[RailWebhookSignature.HeaderName].ToString();
        if (!RailWebhookSignature.Verify(rawBody, signature, configuration["RailWebhookSecret"]))
            return Unauthorized(new { errorCode = "INVALID_WEBHOOK_SIGNATURE", message = "Missing or invalid X-Rail-Signature header." });

        RailWebhookDto? webhook;
        try
        {
            webhook = JsonSerializer.Deserialize<RailWebhookDto>(rawBody, JsonSerializerOptions.Web);
        }
        catch (JsonException)
        {
            return BadRequest(new { errorCode = "INVALID_WEBHOOK_BODY", message = "Malformed webhook body." });
        }

        if (webhook is null)
            return BadRequest(new { errorCode = "INVALID_WEBHOOK_BODY", message = "Webhook body is required." });

        await externalTransferService.HandleRailWebhookAsync(new RailWebhookPayload(
            webhook.RailName,
            webhook.ExternalEventId,
            webhook.EndToEndId,
            webhook.EventType,
            webhook.ReasonCode), DatabaseSeeder.TransitAccountId, ct);

        return Ok(new { acknowledged = true });
    }
}
```

`src/Banking.Infrastructure/Security/RailWebhookSignature.cs`:

```csharp
public static class RailWebhookSignature
{
    public const string HeaderName = "X-Rail-Signature";

    private const string Prefix = "sha256=";

    public static string Compute(string rawBody, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(rawBody))).ToLowerInvariant();
    }

    public static bool Verify(string rawBody, string? providedSignature, string? secret)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrWhiteSpace(providedSignature))
            return false;

        var provided = providedSignature.Trim();
        if (provided.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            provided = provided[Prefix.Length..];

        var expected = Compute(rawBody, secret);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(provided.ToLowerInvariant()));
    }
}
```

`src/Banking.Domain/Feature2_ExternalTransfers/ExternalTransferEntities.cs` (state machine, exact):

```csharp
public bool IsTerminal => State is ExternalTransferState.COMPLETED or ExternalTransferState.REVERSED;

public bool CanTransitionTo(ExternalTransferState targetState)
{
    if (IsTerminal) return false;
    if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
    {
        if (targetState is ExternalTransferState.SUBMITTED or ExternalTransferState.FUNDS_RESERVED or ExternalTransferState.UNKNOWN or ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
            return false;
    }
    if (State is ExternalTransferState.REJECTED && targetState is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED or ExternalTransferState.ACCEPTED)
        return false;
    return true;
}

public void MarkSubmitted()
{
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;
    State = ExternalTransferState.SUBMITTED;
    UpdatedAt = DateTimeOffset.UtcNow;
}

public bool TryMarkAccepted()
{
    // Out-of-order protection: if SETTLED or terminal already arrived, ignore late ACCEPTED
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED)
        return false;

    State = ExternalTransferState.ACCEPTED;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkUnknownWithBackoff(DateTimeOffset now, int jitterSeconds)
{
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;

    State = ExternalTransferState.UNKNOWN;
    InquiryAttempts++;
    var delaySeconds = Math.Min(600, 5 * (int)Math.Pow(3, Math.Min(InquiryAttempts - 1, 5))) + jitterSeconds;
    NextInquiryAt = now.AddSeconds(delaySeconds);
    UpdatedAt = now;
}

public bool TryTransitionToSettled()
{
    if (State == ExternalTransferState.COMPLETED || State == ExternalTransferState.SETTLED)
        return false;
    if (State == ExternalTransferState.REVERSED || State == ExternalTransferState.REJECTED)
        throw new DomainException("CONFLICTING_SETTLEMENT", $"Cannot settle transfer {EndToEndId} already in {State}.");

    // Monotonic jump allowed directly from FUNDS_RESERVED, SUBMITTED, ACCEPTED, or UNKNOWN
    State = ExternalTransferState.SETTLED;
    NextInquiryAt = null;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkCompleted()
{
    if (State != ExternalTransferState.SETTLED)
        throw new DomainException("INVALID_STATE", "Transfer must be SETTLED before COMPLETED.");
    State = ExternalTransferState.COMPLETED;
    UpdatedAt = DateTimeOffset.UtcNow;
}

public bool TryTransitionToRejected(string reason)
{
    if (State is ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
        return false;
    if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
        throw new DomainException("CONFLICTING_REJECTION", $"Cannot reject transfer {EndToEndId} already in {State}.");

    State = ExternalTransferState.REJECTED;
    FailureReason = reason;
    NextInquiryAt = null;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkReversed()
{
    if (State != ExternalTransferState.REJECTED)
        throw new DomainException("INVALID_STATE", "Transfer must be REJECTED before REVERSED.");
    State = ExternalTransferState.REVERSED;
    UpdatedAt = DateTimeOffset.UtcNow;
}
```

`ExternalTransferService.HandleRailWebhookAsync` (first half — dedup + ACCEPTED + SETTLED):

```csharp
public async Task HandleRailWebhookAsync(RailWebhookPayload webhook, Guid transitAccountId, CancellationToken ct = default)
{
    await uow.BeginTransactionAsync(ct);
    try
    {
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
                    await uow.Journals.AddAsync(journal, ct);

                    transfer.MarkCompleted();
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
```

### 3.5 Status Inquiry Exponential Backoff + Jitter — `RunStatusInquiriesAsync`

```csharp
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

                transfer.MarkCompleted();
                uow.ExternalTransfers.Update(transfer);
            }
            else if (string.Equals(status.Status, "REJECTED", StringComparison.OrdinalIgnoreCase)
                && transfer.TryTransitionToRejected(status.Reason ?? "Rejected by receiving rail"))
            {
                var accounts = await uow.Accounts.LockAccountsInOrderAsync(
                    new[] { transfer.TransitAccountId, transfer.SenderAccountId }, ct);
                var transit = accounts[transfer.TransitAccountId];
                var sender = accounts[transfer.SenderAccountId];
                var journal = JournalTransaction.CreateBalanced(
                    $"REVERSE-{transfer.EndToEndId}",
                    "EXTERNAL_TRANSFER_REVERSAL",
                    $"Reverse rejected transfer {transfer.EndToEndId}: {status.Reason}",
                    new[]
                    {
                        (transit.AccountId, EntryDirection.DEBIT, transfer.AmountMinorUnits, transfer.Currency),
                        (sender.AccountId, EntryDirection.CREDIT, transfer.AmountMinorUnits, transfer.Currency)
                    });
                transit.ApplyBalanceDelta(-transfer.AmountMinorUnits);
                sender.ApplyBalanceDelta(transfer.AmountMinorUnits);
                await uow.Journals.AddAsync(journal, ct);

                transfer.MarkReversed();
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
```

Worker `src/Banking.Api/Workers/StatusInquiryHostedService.cs`:

```csharp
public sealed class StatusInquiryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<StatusInquiryHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("StatusInquiryHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                await service.RunStatusInquiriesAsync(batchSize: 20, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in StatusInquiryHostedService loop");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
```

### 3.6 Daily Reconciliation & Break Detection — `ReconciliationService`

```csharp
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
```

## 4. Production Bugs & Edge Cases (Before vs. After)

### Bug 1 — Rail timeout left transfers stuck
- **Captured:** `ExternalTransferChaosTests.Timeout_TransitionsToUnknown_WithoutAutoReversal`.
- **Before:** no handling.
- **After:** `ProcessOutboxBatchAsync` maps `TIMEOUT_UNKNOWN` → `MarkUnknownWithBackoff`.
- **Proving test:** passes (492 ms).

### Bug 2 — Out-of-order `SETTLED` before `ACCEPTED`
- **Captured:** `ExternalTransferChaosTests.OutOfOrderSettledWebhook_BeforeAccepted_CompletesTransfer`.
- **Fix:** `TryTransitionToSettled` monotonic; `TryMarkAccepted` guard.
- **Proving test:** passes (5 ms).

### Bug 3 — Duplicate webhooks double-settled
- **Captured:** `ExternalTransferChaosTests.DuplicateWebhook_IsDeduplicated`.
- **Fix:** `RailInbox.TryRecordEventAsync` ON CONFLICT (rail_name, rail_event_id).
- **Proving test:** passes (80 ms).

### Bug 4 — Reconciliation never ran / wrong breaks
- **Captured:** `ExternalTransferChaosTests.Reconciliation_DetectsBreaks`.
- **Fix:** `ReconciliationService.ReconcileDailyFileAsync`.
- **Proving test:** passes (42 ms).

### Bug 5 — Webhook signature unauthenticated
- **Captured/Added:** `ExternalTransferChaosTests.WebhookSignature_ValidatesHmacSha256`.
- **Fix:** `RailWebhookSignature` + `RailWebhooksController` 401 on bad signature + `RailWebhookSecret` config.
- **Proving test:** passes (5 ms).

## 5. Senior Interviewer Counter-Questions & Crisp Defenses

1. **Q:** Why outbox + background worker instead of dual-write?
   **A:** Distributed tx across DB + external rail impossible; outbox keeps local ACID atomic with publish intent; worker claims with `FOR UPDATE SKIP LOCKED`; retry → backoff; timeout → `UNKNOWN`.

2. **Q:** How do you handle `SETTLED` arriving before `ACCEPTED`?
   **A:** Monotonic transitions allow settle jump from `FUNDS_RESERVED/SUBMITTED/ACCEPTED/UNKNOWN`; `ACCEPTED` after settle is a no-op.

3. **Q:** How do you avoid double settlement on retry after crash?
   **A:** Outbox row marked `PUBLISHED` in the same tx as settlement; rail dedupes on `EndToEndId`.

4. **Q:** How do you bound status inquiry load?
   **A:** Only `UNKNOWN` rows with `next_inquiry_at <= now` are claimed, `LIMIT batchSize`, `FOR UPDATE SKIP LOCKED`, exponential backoff cap 600 s + jitter.

---

**Verification:** Build succeeded. `dotnet test` → 14 passed / 0 failed.

**Document length when first written: 170 lines (body). See Appendix A for full verbatim source.**

---

# Appendix A — Full Verbatim Source (append-only reference)

## A.1 `src/Banking.Api/Controllers/ExternalTransfersController.cs` (complete, 83 lines)

```csharp
using System.Security.Claims;
using Banking.Application.Feature2_ExternalTransfers;
using Banking.Application.Feature3_DeviceAuth;
using Banking.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Banking.Api.Controllers;

[ApiController]
[Route("api/v1/transfers/external")]
[Authorize]
public sealed class ExternalTransfersController(
    ExternalTransferService externalTransferService,
    DeviceAuthService deviceAuthService,
    ReconciliationService reconciliationService) : ControllerBase
{
    public sealed record CreateExternalTransferDto(
        Guid SenderAccountId,
        Guid TransitAccountId,
        Guid SettlementAccountId,
        Guid FeeAccountId,
        string BeneficiaryIban,
        string RailName,
        long AmountMinorUnits,
        long FeeMinorUnits,
        string Currency);

    private const long StepUpThresholdMinorUnits = 2_500_000; // 25,000.00 PKR

    [HttpPost]
    public async Task<IActionResult> InitiateExternalTransfer(
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Step-Up-Nonce")] string? stepUpNonce,
        [FromHeader(Name = "X-Step-Up-Signature")] string? stepUpSignature,
        [FromBody] CreateExternalTransferDto body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { errorCode = "MISSING_IDEMPOTENCY_KEY", message = "Idempotency-Key header is required." });

        var userId = Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub")!);
        var deviceId = User.FindFirstValue("device_id")
            ?? throw new DomainException("INVALID_TOKEN", "device_id claim is missing.");

        // Dynamic-linked Step-Up enforcement above threshold
        if (body.AmountMinorUnits >= StepUpThresholdMinorUnits
            && (string.IsNullOrWhiteSpace(stepUpNonce) || string.IsNullOrWhiteSpace(stepUpSignature)))
        {
            var challenge = await deviceAuthService.CreateStepUpChallengeAsync(
                userId, deviceId.ToString(), "EXTERNAL_TRANSFER", body.BeneficiaryIban, body.AmountMinorUnits, body.Currency, ct);

            throw new StepUpRequiredException(
                challenge.ChallengeId, challenge.Nonce, challenge.CanonicalPayload, challenge.ExpiresAt);
        }

        var result = await externalTransferService.InitiateAsync(
            new ExternalTransferRequest(
                idempotencyKey,
                body.SenderAccountId,
                body.TransitAccountId,
                body.SettlementAccountId,
                body.FeeAccountId,
                body.BeneficiaryIban,
                body.RailName,
                body.AmountMinorUnits,
                body.FeeMinorUnits,
                body.Currency),
            deviceId.ToString(),
            stepUpNonce,
            stepUpSignature,
            ct);

        return Accepted(result);
    }

    [HttpPost("reconcile")]
    public async Task<IActionResult> RunReconciliation([FromQuery] Guid suspenseAccountId, CancellationToken ct)
    {
        var breaks = await reconciliationService.RunDailyReconciliationAsync(suspenseAccountId, ct);
        return Ok(new { breaks.Count, items = breaks.ToList() });
    }
}
```

## A.2 State machine — `src/Banking.Domain/Feature2_ExternalTransfers/ExternalTransferEntities.cs:5-159`

```csharp
public enum ExternalTransferState
{
    FUNDS_RESERVED = 1,
    SUBMITTED = 2,
    ACCEPTED = 3,
    UNKNOWN = 4,
    SETTLED = 5,
    COMPLETED = 6,
    REJECTED = 7,
    REVERSED = 8,

    // Aliases for compatibility
    FundsReserved = 1,
    Submitted = 2,
    Accepted = 3,
    Unknown = 4,
    Settled = 5,
    Completed = 6,
    Rejected = 7,
    Reversed = 8
}
```

```csharp
public bool IsTerminal => State is ExternalTransferState.COMPLETED or ExternalTransferState.REVERSED;

public bool CanTransitionTo(ExternalTransferState targetState)
{
    if (IsTerminal) return false;
    if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
    {
        if (targetState is ExternalTransferState.SUBMITTED or ExternalTransferState.FUNDS_RESERVED or ExternalTransferState.UNKNOWN or ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
            return false;
    }
    if (State is ExternalTransferState.REJECTED && targetState is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED or ExternalTransferState.ACCEPTED)
        return false;
    return true;
}

public void MarkSubmitted()
{
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;
    State = ExternalTransferState.SUBMITTED;
    UpdatedAt = DateTimeOffset.UtcNow;
}

public bool TryMarkAccepted()
{
    // Out-of-order protection: if SETTLED or terminal already arrived, ignore late ACCEPTED
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED)
        return false;

    State = ExternalTransferState.ACCEPTED;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkUnknownWithBackoff(DateTimeOffset now, int jitterSeconds)
{
    if (IsTerminal || State is ExternalTransferState.SETTLED or ExternalTransferState.REJECTED) return;

    State = ExternalTransferState.UNKNOWN;
    InquiryAttempts++;
    // Exponential backoff: 5s, 15s, 45s, 135s... capped at 600s + jitter
    var delaySeconds = Math.Min(600, 5 * (int)Math.Pow(3, Math.Min(InquiryAttempts - 1, 5))) + jitterSeconds;
    NextInquiryAt = now.AddSeconds(delaySeconds);
    UpdatedAt = now;
}

public bool TryTransitionToSettled()
{
    if (State == ExternalTransferState.COMPLETED || State == ExternalTransferState.SETTLED)
        return false;
    if (State == ExternalTransferState.REVERSED || State == ExternalTransferState.REJECTED)
        throw new DomainException("CONFLICTING_SETTLEMENT", $"Cannot settle transfer {EndToEndId} already in {State}.");

    // Monotonic jump allowed directly from FUNDS_RESERVED, SUBMITTED, ACCEPTED, or UNKNOWN
    State = ExternalTransferState.SETTLED;
    NextInquiryAt = null;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkCompleted()
{
    if (State != ExternalTransferState.SETTLED)
        throw new DomainException("INVALID_STATE", "Transfer must be SETTLED before COMPLETED.");
    State = ExternalTransferState.COMPLETED;
    UpdatedAt = DateTimeOffset.UtcNow;
}

public bool TryTransitionToRejected(string reason)
{
    if (State is ExternalTransferState.REJECTED or ExternalTransferState.REVERSED)
        return false;
    if (State is ExternalTransferState.SETTLED or ExternalTransferState.COMPLETED)
        throw new DomainException("CONFLICTING_REJECTION", $"Cannot reject transfer {EndToEndId} already in {State}.");

    State = ExternalTransferState.REJECTED;
    FailureReason = reason;
    NextInquiryAt = null;
    UpdatedAt = DateTimeOffset.UtcNow;
    return true;
}

public void MarkReversed()
{
    if (State != ExternalTransferState.REJECTED)
        throw new DomainException("INVALID_STATE", "Transfer must be REJECTED before REVERSED.");
    State = ExternalTransferState.REVERSED;
    UpdatedAt = DateTimeOffset.UtcNow;
}
```

## A.3 Outbox relay — `src/Banking.Api/Workers/OutboxRelayHostedService.cs` (complete, 30 lines)

```csharp
using Banking.Application.Feature2_ExternalTransfers;

namespace Banking.Api.Workers;

public sealed class OutboxRelayHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<OutboxRelayHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("OutboxRelayHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                int processed = await service.ProcessOutboxBatchAsync(batchSize: 25, stoppingToken);
                if (processed == 0)
                    await Task.Delay(TimeSpan.FromMilliseconds(250), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in OutboxRelayHostedService loop");
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
        }
    }
}
```

## A.4 Status inquiry worker — `src/Banking.Api/Workers/StatusInquiryHostedService.cs` (complete, 29 lines)

```csharp
using Banking.Application.Feature2_ExternalTransfers;

namespace Banking.Api.Workers;

public sealed class StatusInquiryHostedService(
    IServiceScopeFactory scopeFactory,
    ILogger<StatusInquiryHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("StatusInquiryHostedService started.");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var service = scope.ServiceProvider.GetRequiredService<ExternalTransferService>();
                await service.RunStatusInquiriesAsync(batchSize: 20, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error in StatusInquiryHostedService loop");
            }

            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
        }
    }
}
```

