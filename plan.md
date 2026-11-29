# Banking Engine: Single-Pass Repair & Completion Guide for AI Agent

## Context & Goal
This repository (`Banking.sln`) already contains the partial C# implementation across `Banking.Domain`, `Banking.Application`, `Banking.Infrastructure`, `Banking.Api`, and `Banking.Tests`.
**Do NOT rewrite from scratch.** Inspect the existing files, resolve all remaining build errors, configure EF Core constraints + an idempotent `DatabaseSeeder` (no external `init.sql`), add the `client-rnw/` React Native Web client, and verify `dotnet build` and `dotnet test` pass with **0 errors**.

---

## 1. Exact Root Causes of Current Compiler Errors (Fix First)

### A. Duplicate Files & Namespace Collisions (`CS0101`, `CS0111`)
- Previous zip extractions left overlapping files in `src/Banking.Domain/` (e.g., individual entity files alongside combined files like `JournalAndLedger.cs`, `ExternalTransferEntities.cs`, `AuthEntities.cs`).
- **Action:** Audit every `.cs` file in `src/Banking.Domain` and `src/Banking.Application`. Delete duplicate type definitions so each class, enum, and interface exists in **only one file**.

### B. Single Source of Truth for `IUnitOfWork` & Repositories (`CS0246`, `CS1061`)
- `IUnitOfWork`, `IImmutableRepository<T>`, `IRepository<T>`, and specialized repository interfaces (`IAccountRepository`, `IIdempotencyRepository`, `IExternalTransferRepository`, `IOutboxRepository`, `IRailInboxRepository`, `ITokenFamilyRepository`) MUST live **only** in `Banking.Domain.Common`.
- Delete any duplicate `IUnitOfWork` or repository interfaces inside `Banking.Application`.
- Ensure `Banking.Application.csproj` references `..\Banking.Domain\Banking.Domain.csproj`.

### C. Generic Constraint Mismatch (`CS0311`)
- Mutable entities (`Account`, `ExternalTransfer`, `UserDevice`, `TokenFamily`, `RefreshToken`, `StepUpChallenge`, `ReconciliationBreak`) do **NOT** implement `IImmutableEntity`.
- Only append-only entities (`JournalTransaction`, `LedgerEntry`, `OutboxEvent`, `RailInboxEvent`) implement `IImmutableEntity`.
- Therefore:
  - `public interface IImmutableRepository<T> where T : class, IImmutableEntity`
  - `public interface IRepository<T> where T : class` (**DO NOT** inherit from `IImmutableRepository<T>`)
  - `public interface IImmutableService<T> where T : class, IImmutableEntity`
  - `public interface IService<T> where T : class` (**DO NOT** inherit from `IImmutableService<T>`)

### D. Constructor & Method Signature Alignment (`CS1729`, `CS7036`, `CS1503`)
- Standardize `DomainException(string code, string message)` across `Banking.Domain.Common` and all `throw new DomainException(...)` calls in `Banking.Application`.
- Align `Banking.Application` service calls (`InternalTransferService`, `LedgerQueryService`, `ExternalTransferService`, `ReconciliationService`, `DeviceAuthService`) and `Banking.Infrastructure` repository implementations with the exact entity constructors and `IUnitOfWork` properties in `Banking.Domain`.

---

## 2. How Each Feature Works & Must Be Wired

### Feature 1: Double-Entry Ledger & Atomic Idempotent Internal Transfers
- **Money Type:** All balances/amounts are `long` (`BIGINT`) minor units (`paisa`/`cents`).
- **Immutability:** `BankDbContext.SaveChangesAsync()` throws `InvalidOperationException` if any `IImmutableEntity` has `EntityState.Modified` or `EntityState.Deleted`.
- **Deadlock Prevention (`40P01`):** `AccountRepository.LockAccountsInOrderAsync` sorts all participating account IDs (`SenderAccountId`, `ReceiverAccountId`, `FeeAccountId`) ascending and executes `SELECT * FROM accounts WHERE "AccountId" = ANY({sortedIds}) ORDER BY "AccountId" ASC FOR UPDATE` via `FromSqlInterpolated`.
- **Idempotency:** `IdempotencyRepository.TryClaimAsync` uses `INSERT INTO idempotency_keys ... ON CONFLICT ("IdempotencyKey") DO NOTHING` inside the transfer transaction; concurrent duplicates lock the existing row (`FOR UPDATE`), verify `RequestHash`, and return the cached JSON result.

### Feature 2: External Transfers, Transactional Outbox, Chaos Rail & Reconciliation
- **Atomic Outbox:** `ExternalTransferService.InitiateTransferAsync` debits `SenderAccountId`, credits `TransitAccountId`, creates `ExternalTransfer(FundsReserved)`, and inserts `OutboxEvent(PENDING)` in one `IUnitOfWork` commit. `OutboxRelayHostedService` polls via `FOR UPDATE SKIP LOCKED`.
- **Timeout Handling:** On `TimeoutException` from `IRailGatewayClient`, transition `ExternalTransfer` to `Unknown` (never blind-reverse) and set `NextInquiryAt = UtcNow.AddSeconds(5)`.
- **Out-of-Order & Duplicate Webhooks:** `RailInboxRepository` deduplicates `(RailName, RailEventId)` via `ON CONFLICT DO NOTHING`. `ExternalTransfer` allows monotonic transitions (`FundsReserved -> Settled` when async webhook beats sync `Accepted`) and ignores late `Accepted` events once `Settled`/`Completed`.
- **Status Inquiry Backoff:** `StatusInquiryHostedService` uses capped exponential backoff with jitter: `Math.Min(600, 5 * Math.Pow(3, attempt)) + Random.Shared.Next(1, 5)` seconds.
- **Reconciliation:** `ReconciliationService` compares settled internal ledger entries against `ChaosRailSimulator.GetSettlementReportAsync(date)` and logs `ReconciliationBreak` rows (`MissingInternal`, `MissingRail`, `AmountMismatch`) against `SuspenseAccountId`.

### Feature 3: Device-Bound Asymmetric Auth, Rotating Tokens & Step-Up
- **Zero Redis:** Everything persists in PostgreSQL; access tokens are 5-minute stateless JWTs.
- **Hardware Login:** `EcdsaJwtCryptoVerifier` verifies ECDSA P-256 signatures (supporting both 64-byte IEEE P1363 mobile format and DER format).
- **10-Second Refresh Grace Window:** `DeviceAuthService.RefreshAsync` locks `TokenFamily` (`FOR UPDATE`). If `RefreshToken.UsedAt != null`:
  - Within `<= 10` seconds and `ChildRawToken != null`: return the already-minted child token pair (avoids false logouts on parallel mobile dashboard calls).
  - After `> 10` seconds: call `family.Revoke(...)` and throw `DomainException("TOKEN_REUSE_DETECTED", ...)`.
- **Biometric Key Rotation (`POST /api/v1/auth/devices/rekey`):** Increments `UserDevice.KeyVersion`, updates `PublicKeyPem`, and revokes all `TokenFamily` rows for the old `KeyVersion`.
- **Dynamic Step-Up (`403 STEP_UP_REQUIRED`):** External transfers `> 2,500,000` minor units require `X-Step-Up-Nonce` + `X-Step-Up-Signature` matching `SHA256($"{userId}|{action}|{beneficiaryIban}|{amountMinorUnits}|{currency}|{nonce}")`, consuming `StepUpChallenge` inside the transfer transaction.

---

## 3. EF Core Schema Constraints & Idempotent `DatabaseSeeder` (No `init.sql`)
1. **Configure all constraints in `BankDbContext.OnModelCreating`:**
   - `accounts`: `HasCheckConstraint("chk_overdraft_non_negative", "\"OverdraftLimit\" >= 0")` and `HasCheckConstraint("chk_available_balance_non_negative", "(\"LedgerBalance\" - \"PendingHolds\" + \"OverdraftLimit\") >= 0")`.
   - `ledger_entries`: `HasCheckConstraint("chk_ledger_amount_positive", "\"Amount\" > 0")` and index on `(AccountId, CreatedAt)`.
   - `external_transfers`: `HasCheckConstraint("chk_ext_amount_positive", "\"AmountMinorUnits\" > 0")` and unique indexes on `EndToEndId` and `IdempotencyKey`.
   - `rail_inbox_events`: composite key `(RailName, RailEventId)`.
   - `step_up_challenges`: unique index on `Nonce`.
2. **Create `Banking.Infrastructure/Persistence/DatabaseSeeder.cs` and call it at startup in `Banking.Api/Program.cs`:**
   - Run `bool createdNow = await db.Database.EnsureCreatedAsync(ct);` (creates DB/tables/constraints if missing; skips if already existing).
   - Run idempotent PostgreSQL trigger SQL (`CREATE OR REPLACE FUNCTION prevent_ledger_mutation() ... DROP TRIGGER IF EXISTS trg_immutable_ledger_entries ON ledger_entries; CREATE TRIGGER trg_immutable_ledger_entries ...`).
   - Check `if (!createdNow && await db.Accounts.AnyAsync(ct)) return;` to skip seeding if data already exists; otherwise seed `FeeIncome`, `Transit`, `Suspense`, and demo customer accounts (`Alice`, `Bob`).

---

## 4. Supportive Files to Complete
1. **`Banking.Api`:** Ensure `Program.cs` registers all repositories, services, `ChaosRailSimulator`, `OutboxRelayHostedService`, `StatusInquiryHostedService`, `DomainExceptionMiddleware`, JWT Bearer auth, and invokes `DatabaseSeeder.InitializeAndSeedAsync`. Include `docker-compose.yml` for `postgres:16`.
2. **`Banking.Tests`:** Ensure xUnit tests cover:
   - Append-only `LedgerEntry` mutation throwing `InvalidOperationException`.
   - `InternalTransferService` balanced double-entry & overdraft rejection.
   - `ExternalTransferService` `Unknown` timeout transition, out-of-order `SETTLED` webhook, and reconciliation break detection.
   - `DeviceAuthService` 10s parallel refresh grace window, post-10s `TokenFamily` revocation, `/devices/rekey` version bump, and dynamic-linked step-up verification.
3. **`client-rnw/` (React Native + React Native Web TypeScript):**
   - `src/security/deviceKeyManager.ts` (WebCrypto / mobile ECDSA P-256 signing).
   - `src/api/bankingClient.ts` (per-tap `Idempotency-Key` UUID reuse on retry, single-flight `401` refresh promise queue, `403 STEP_UP_REQUIRED` interception).
   - `src/components/InternalTransferScreen.tsx` & `src/components/StepUpModal.tsx`.

---

## 5. Final Acceptance Commands
Run these commands in the solution root and fix any remaining issues until all pass:
```bash
dotnet restore
dotnet build
dotnet test
```
