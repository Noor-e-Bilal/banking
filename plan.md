Perform a complete, single-pass fix across the solution to resolve all 10 identified runtime/logic bugs, configure EF Core constraints + idempotent startup seeding, add full xUnit test coverage for all 3 features, and generate the React Native / React Native Web client (`src/client/`).

### 1. Fix `Banking.Domain` & `Banking.Infrastructure` Persistence
- In `src/Banking.Domain/Feature3_DeviceAuth/DeviceAuthEntities.cs`:
  - Update `RefreshToken.MarkUsed(DateTimeOffset now, string replacedByRawToken)` so it sets both `UsedAt = now` and `ReplacedByRawToken = replacedByRawToken`.
  - Change `AuthChallenge.DeviceId` from `Guid` to `string` to match `UserDevice.DeviceId` and `TokenFamily.DeviceId`.
- In `src/Banking.Infrastructure/Persistence/BankDbContext.cs`:
  - Add EF Core Fluent API check constraints in `OnModelCreating`:
    - `accounts`: `HasCheckConstraint("chk_overdraft_non_negative", "overdraft_limit >= 0")` and `HasCheckConstraint("chk_available_balance_non_negative", "(ledger_balance - pending_holds + overdraft_limit) >= 0")`.
    - `ledger_entries`: `HasCheckConstraint("chk_ledger_amount_positive", "amount > 0")`.
    - `external_transfers`: `HasCheckConstraint("chk_ext_amount_positive", "amount_minor_units > 0")`.
- Create `src/Banking.Infrastructure/Persistence/DatabaseSeeder.cs` with `InitializeAndSeedAsync(BankDbContext db, CancellationToken ct = default)`:
  - Call `bool createdNow = await db.Database.EnsureCreatedAsync(ct);` (creates DB, tables, and constraints if missing; skips if DB already exists).
  - Execute idempotent PostgreSQL trigger DDL (`CREATE OR REPLACE FUNCTION prevent_ledger_mutation() ... DROP TRIGGER IF EXISTS trg_immutable_ledger_entries ON ledger_entries; CREATE TRIGGER trg_immutable_ledger_entries BEFORE UPDATE OR DELETE ON ledger_entries FOR EACH ROW EXECUTE FUNCTION prevent_ledger_mutation();`).
  - If `!createdNow && await db.Accounts.AnyAsync(ct)` return early; otherwise seed system accounts (`FeeIncome` `11111111-1111-1111-1111-111111111111`, `Transit` `22222222-2222-2222-2222-222222222222`, `Settlement` `44444444-4444-4444-4444-444444444444`, `Suspense` `33333333-3333-3333-3333-333333333333`) and demo customer accounts (`Alice` `aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa` with `10,000,000` balance and `500,000` overdraft; `Bob` `bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb` with `5,000,000` balance).

### 2. Fix `ExternalTransferService` & `ReconciliationService` (`Banking.Application`)
- Inject `IRailGatewayClient railClient` into `ExternalTransferService(IUnitOfWork uow, IRailGatewayClient railClient, Guid settlementAccountId)`.
- Support optional step-up verification inside `ExternalTransferService.InitiateAsync` (passing `DeviceId`, `StepUpNonce`, `StepUpSignature`) so step-up challenge consumption commits atomically with the ledger debit.
- Implement `ProcessOutboxBatchAsync(int batchSize, CancellationToken ct)`:
  - Claim pending outbox rows (`uow.OutboxEvents.ClaimPendingBatchAsync`), load locked `ExternalTransfer`, call `transfer.MarkSubmitted()`, and invoke `railClient.SubmitTransferAsync(transfer, ct)`.
  - If `!result.Accepted && result.RejectionReason == "TIMEOUT_UNKNOWN"` (or `TimeoutException`), call `transfer.MarkUnknownWithBackoff(DateTimeOffset.UtcNow, Random.Shared.Next(1, 5))` (never auto-reversing!) and mark outbox event published.
  - If `!result.Accepted` (explicit rejection), transition to `Rejected`, post reversal ledger entry (`Transit -> Sender`), and call `transfer.MarkReversed()`.
  - If `result.Accepted`, call `transfer.TryMarkAccepted()` and mark outbox event published.
- Implement `RunStatusInquiriesAsync(int batchSize, CancellationToken ct)`:
  - Claim due `UNKNOWN` transfers (`uow.ExternalTransfers.ClaimDueUnknownForInquiryAsync`), query `railClient.QueryStatusAsync`, settle (`Transit -> Settlement` + `MarkCompleted`) on `"SETTLED"`, reverse (`Transit -> Sender` + `MarkReversed`) on `"REJECTED"`, or call `transfer.MarkUnknownWithBackoff(DateTimeOffset.UtcNow, Random.Shared.Next(1, 5))` on `"PENDING"`.
- Implement `ReconciliationService.RunDailyReconciliationAsync(Guid suspenseAccountId, CancellationToken ct)` by fetching `railClient.GetSettlementReportAsync(DateOnly.FromDateTime(DateTime.UtcNow), ct)` and delegating to `ReconcileDailyFileAsync`.

### 3. Fix `DeviceAuthService` (`Banking.Application`)
- In `IssueLoginChallengeAsync(string deviceId, CancellationToken ct)`: call `await uow.BeginTransactionAsync(ct)` before adding `AuthChallenge` (storing `deviceId` as `string`) and commit.
- In `LoginWithDeviceSignatureAsync`: load and lock the `AuthChallenge` by `challengeNonce`, verify `!challenge.Consumed && challenge.ExpiresAt > now && challenge.DeviceId == deviceId`, and call `challenge.MarkConsumed()` inside the transaction.
- In `RotateRefreshTokenAsync`:
  - Call `token.MarkUsed(now, nextRawRefresh)` when rotating.
  - Inside `IsWithinParallelGraceWindow`, return `token.ReplacedByRawToken!` (the raw child token, NOT `child.TokenHash`).

### 4. Fix `Banking.Api` Controllers & `Program.cs`
- In `Program.cs`:
  - Register `builder.Services.AddSingleton(new ChaosConfiguration());`.
  - Register a `ClientWebPolicy` CORS policy for the local Expo / React Native Web origins (`http://localhost:8081`, `http://localhost:19006`, `http://localhost:3000`) with `AllowAnyHeader()` / `AllowAnyMethod()`, and call `app.UseCors("ClientWebPolicy")` before `UseAuthentication()`.
  - Register `ExternalTransferService` using a factory supplying `settlementAccountId` (`Guid.Parse("44444444-4444-4444-4444-444444444444")`) alongside `IUnitOfWork` and `IRailGatewayClient`.
  - Call `await DatabaseSeeder.InitializeAndSeedAsync(db);` inside a startup scope before `app.Run()`.
- In `AuthController.cs`:
  - Update `ChallengeDto(string DeviceId)`, `LoginDto(string DeviceId, string ChallengeNonce, string SignatureBase64)`, `RefreshDto(string RefreshToken, string DeviceId)`, and `RekeyDeviceDto(string DeviceId, string NewPublicKeyPem, bool SecondaryVerificationProof)` so `Guid.Empty` is never passed on `/refresh` and `Nonce` is passed on `/login`.
- In `ExternalTransfersController.cs`:
  - Replace `X-Step-Up-Challenge-Id` with `[FromHeader(Name = "X-Step-Up-Nonce")] string? stepUpNonce`.
  - When `stepUpNonce` and `stepUpSignature` are supplied on retry, reconstruct the canonical payload (`$"action=EXTERNAL_TRANSFER;beneficiary={body.BeneficiaryIban};amount={body.AmountMinorUnits};currency={body.Currency.ToUpperInvariant()};nonce={stepUpNonce}"`) without dereferencing a null `challenge` variable, and verify/consume inside `ExternalTransferService.InitiateAsync`.
- In `RailWebhooksController.cs`:
  - Read the raw request body, validate the `X-Rail-Signature` HMAC-SHA256 header against the `RailWebhookSecret` setting, and return `401 Unauthorized` when missing or invalid.

### 5. Complete `tests/Banking.Tests/` & `src/client/`
- Add `ExternalTransferChaosTests.cs` and `DeviceAuthSecurityTests.cs` (plus full double-entry/idempotency tests in `LedgerInvariantTests.cs`) verifying:
  - Feature 1: Balanced double-entry + fee split + overdraft rejection + idempotency payload conflict.
  - Feature 2: Timeout transitioning to `UNKNOWN` without auto-reversal, out-of-order `SETTLED` webhook arriving before `ACCEPTED`, duplicate webhook deduplication, reconciliation break detection, and HMAC-SHA256 webhook signature validation.
  - Feature 3: Parallel `/refresh` within 10s returning the valid raw child token, replay after 10s revoking the `TokenFamily`, `/devices/rekey` incrementing `KeyVersion` and revoking old sessions, and dynamic-linked step-up rejecting tampered amounts.
- Create `src/client/` (Expo React Native + React Native Web TypeScript; entry `index.js` at repo root) with `deviceKeyManager.ts` (WebCrypto ECDSA P-256), `bankingClient.ts` (per-tap `Idempotency-Key`, single-flight `401` refresh queue, and `403 STEP_UP_REQUIRED` retry), `InternalTransferScreen.tsx`, and `StepUpModal.tsx`.

Run `dotnet build` and `dotnet test` and confirm 0 errors and all tests passing.
