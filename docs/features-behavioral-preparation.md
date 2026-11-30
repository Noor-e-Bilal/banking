# Behavioral Preparation: Banking Features

This document paraphrases the notes in `tmp/features-behaviral-preparetion.txt` into easier, human-friendly language. Each feature is explained with the same 12 behavioral points, so the whole story is easy to understand and easy to tell in an interview.

## Quick Summary

The three features show how the team handled real problems in money movement. Feature 1 is about safe internal transfers, duplicate retries, deadlocks, and ledger integrity. Feature 2 is about external transfers, delayed or out-of-order rail updates, the transactional outbox, and reconciliation. Feature 3 is about device-bound authentication, refresh-token rotation, and step-up security for high-value transfers. Each story follows the same flow: what went wrong, how it was fixed, what was learned, and what the final result was.

---

# Feature 1: Double-Entry Ledger and Atomic Idempotent Internal Transfers

## 1. The Challenge

Mobile users often had unstable internet connections. When a transfer timed out, the app retried it very quickly. Sometimes two identical retry requests reached the server at the same time. The second request checked the idempotency table before the first request had finished saving, which could cause duplicate key errors or even double deductions. We solved this by claiming the idempotency key atomically inside the transfer transaction. If a duplicate request arrived while the first one was still running, it waited for the first transaction to finish, checked that the payload was the same, and returned the same receipt.

## 2. A Mistake and How We Fixed It

We had already sorted sender and receiver accounts to prevent deadlocks, but then we added a shared Fee Income account. Transfers locked the fee account after the user accounts, while the end-of-day fee sweep locked the fee account first. Under a 50-thread load test, PostgreSQL killed about 14% of concurrent transactions with deadlocks. We fixed it by creating one locking helper that gathered every account involved in a transaction, sorted all account IDs in ascending order, and locked all rows in one sorted batch before touching any balance.

## 3. What I Enjoyed

I enjoyed designing the property-based invariant test suite. Instead of relying on two or three happy-path unit tests, we ran thousands of random concurrent transfers, fees, and reversals against the database. Every time, the basic accounting rule held true: total debits equal total credits. Seeing that rule hold under random load gave real confidence in the engine.

## 4. Leadership and Ownership

I took ownership of data integrity across three layers instead of depending only on developer discipline. We enforced immutability at compile time with an append-only repository interface that had no update or delete methods. We enforced it at runtime with an EF Core `SaveChanges` guard that blocked changes to ledger entries. We also enforced it in the database with a PostgreSQL trigger that forbade `UPDATE` and `DELETE`.

## 5. A Conflict and How We Resolved It

A teammate and I had a healthy debate about optimistic locking versus pessimistic locking for account balances. Optimistic locking used version numbers and retries; pessimistic locking used `SELECT ... FOR UPDATE`. Instead of arguing in theory, we ran a concurrent load test with bursty traffic on shared accounts. The test showed that optimistic locking caused heavy retry storms under contention, while pessimistic locking with sorted IDs kept latency predictable and removed failed retries.

## 6. What I Would Do Differently

In early prototypes, we calculated balances by summing ledger rows on every request. That worked fine with 100 rows, but it would not scale when an active account reached 100,000 or more entries. If I started again, I would design the materialized running balance from day one, update it inside the same ACID transaction as the immutable ledger entries, and add a periodic drift check to compare the stored balance with the ledger.

## 7. Problem Solving

Sometimes transfers failed under high concurrency even when accounts had plenty of money. I inspected PostgreSQL deadlock graphs and found a circular wait between live transfers and background fee sweeps. They were locking the shared fee account in opposite orders. I fixed it permanently with global ascending ID sorting, so every transaction acquired locks in the same order.

## 8. Collaboration and Teamwork

I worked closely with the React Native mobile engineers to define the Idempotency-Key lifecycle. We agreed to generate the UUID once when the user opened the confirmation screen and reuse it across automatic network retries. We also agreed to return a clear 422 conflict error if a client reused a key with a tampered amount.

## 9. Unclear or Changing Requirements

Product initially asked for a single "Account Balance" figure on the transfer screen. I clarified the difference between Ledger Balance, which is settled money, and Available Balance, which is Ledger Balance minus pending holds plus the overdraft limit. We made sure the transfer engine always checks Available Balance so pending card authorizations can never be double-spent.

## 10. Technical Decisions and Trade-offs

We stored money as long integer minor units, such as paisa or cents, instead of float or double. We also stored a materialized running balance next to the append-only ledger lines. Integer arithmetic avoids floating-point rounding drift, like the classic `0.1 + 0.2` problem. Materialized balances give fast O(1) reads without sacrificing the complete double-entry audit trail.

## 11. Testing and Quality

We built an automated xUnit suite. It tested append-only immutability, so trying to edit a ledger entry threw an `IMMUTABILITY_VIOLATION`. It tested balanced double-entry postings, so `SUM(DEBIT) == SUM(CREDIT)` with fee splits. It tested overdraft enforcement, returning `INSUFFICIENT_FUNDS` when the limit was breached. It also tested idempotency payload tampering, rejecting it with `IDEMPOTENCY_PAYLOAD_MISMATCH`.

## 12. Result and Impact

The result was a reduction in database deadlocks from 14% to 0% under concurrent load. We guaranteed zero balance drift, meaning total debits always equaled total credits across all randomized test runs. We also prevented duplicate charges when mobile clients retried timed-out requests.

---

# Feature 2: External Transfer Lifecycle, Transactional Outbox, Chaos Rail, and Reconciliation

## 1. The Challenge

Under simulated network jitter, the external payment rail's asynchronous `SETTLED` webhook often arrived just milliseconds before the synchronous `ACCEPTED` response finished committing. Sometimes the same webhook was replayed more than once. A rigid linear state machine rejected valid settlements as illegal transitions. We solved this by adding an Inbox deduplication table keyed by rail name and rail event ID, and by redesigning the transfer state machine with monotonic precedence. `SETTLED` could jump directly from `FUNDS_RESERVED` or `SUBMITTED`, while late `ACCEPTED` callbacks safely did nothing.

## 2. A Mistake and How We Fixed It

In the first version, when the payment rail timed out after 10 seconds, the system treated the timeout as a failure and immediately refunded the customer. Twenty-five seconds later, the rail sent a delayed `SETTLED` webhook. The recipient received the funds while the sender kept the refund, which was a double payout. We fixed it by replacing blind timeout reversals with an explicit `UNKNOWN` state. When a rail times out, the funds stay safely locked in the transit account while a background Status Inquiry worker polls the rail using the unique `EndToEndId`. We reverse funds only if the rail explicitly confirms `REJECTED`.

## 3. What I Enjoyed

I enjoyed building the standalone Chaos Rail Simulator. It injected configurable socket timeouts, duplicate webhooks, and out-of-order callbacks. Watching the system break under chaotic conditions and then watching the transactional outbox, inbox deduplication, and reconciliation engine recover with zero lost funds made distributed systems theory feel tangible.

## 4. Leadership and Ownership

I proactively built an automated Daily Reconciliation Engine and a Suspense Account workflow instead of stopping once the API happy path worked. External rails and internal databases can always drift because of network anomalies. We made sure every discrepancy was automatically isolated and flagged for resolution.

## 5. A Conflict and How We Resolved It

A teammate and I discussed whether to publish external payment instructions directly to a message broker inside the API request, or to use a Transactional Outbox table in PostgreSQL. I explained the dual-write failure mode: if a pod crashes right after committing the database debit but before publishing to the broker, the customer's money disappears without ever reaching the rail. Persisting the `OutboxEvent` inside the same ACID database transaction guaranteed at-least-once delivery without distributed two-phase commits.

## 6. What I Would Do Differently

At first, the Status Inquiry worker polled every `UNKNOWN` transfer on a fixed 5-second timer. When a simulated receiving bank went down and left 200 transfers in `UNKNOWN`, the worker hit the rail with 2,400 requests per minute and triggered `429 Too Many Requests` throttling. From day one, I would build capped exponential backoff with random jitter: 5 seconds, then 15, then 45, then 120, capped at 600 seconds plus random seconds.

## 7. Problem Solving

Valid settlement webhooks were landing in the dead-letter queue during load tests. I correlated webhook timestamps with API commit logs and found the race between asynchronous `SETTLED` callbacks and synchronous `ACCEPTED` responses. I solved it by verifying webhook authenticity with HMAC-SHA256 using the `X-Rail-Signature` header, deduplicating through the Inbox table, and allowing forward-only state jumps.

## 8. Collaboration and Teamwork

I worked with Product and UX designers to translate the backend `UNKNOWN` timeout state into clear user messaging. Instead of showing a misleading "Transfer Failed, Try Again" button, which causes users to send twice, we agreed on a "Verifying with Recipient Bank" status badge. It updates automatically once the Status Inquiry worker resolves the transfer.

## 9. Unclear or Changing Requirements

Product originally asked for instant confirmation or instant refund on all external transfers. I clarified that external payment rails operate across separate banking networks where timeouts are inevitable. We aligned stakeholders on a three-outcome lifecycle: Completed, Verifying or Unknown, and Reversed only after an explicit rejection.

## 10. Technical Decisions and Trade-offs

We routed outgoing funds through an intermediate Transit liability account. The sender pays into Transit on initiation, and then Transit pays Settlement when the rail confirms. The alternative was debiting the sender directly against the central bank settlement account. Separating reservation from settlement keeps the central settlement account clean, makes reversals easy if a rail rejects the payment, and simplifies daily reconciliation.

## 11. Testing and Quality

We built an automated xUnit chaos suite in `ExternalTransferChaosTests.cs`. It proved that rail timeouts moved transfers to `UNKNOWN` with zero auto-reversals. It proved that out-of-order `SETTLED` webhooks arriving before `ACCEPTED` completed settlement cleanly, while late `ACCEPTED` events did nothing. It proved that duplicate webhooks were deduplicated so settlement journals posted only once. It proved that HMAC-SHA256 webhook verification rejected tampered payloads and wrong secrets. It also proved that daily reconciliation correctly flagged `AMOUNT_MISMATCH` and `MISSING_IN_LEDGER` breaks.

## 12. Result and Impact

The result was the elimination of 100% of double payouts during simulated rail timeouts. We absorbed out-of-order and duplicate webhooks with zero dropped settlements. We also automated end-of-day discrepancy detection, so reconciliation became a routine check instead of a manual investigation.

---

# Feature 3: Device-Bound Asymmetric Auth and Dynamic-Linked Step-Up

## 1. The Challenge

When users opened the mobile app after a few minutes, the home screen fired three API calls at the exact same millisecond: balances, transactions, and limits. All three tried to refresh the expired 5-minute access token at once. That triggered false-positive theft alarms and logged innocent users out. We fixed it by locking the `TokenFamily` row during refresh with `FOR UPDATE` and adding a 10-second grace window. Parallel requests from the same device received the already-minted child token, while any replay after 10 seconds revoked the entire session family.

## 2. A Mistake and How We Fixed It

Hardware keys in the Secure Enclave or Android Keystore self-destruct when a user adds a new fingerprint in phone settings. This is a security feature to stop a thief from adding their own fingerprint. But legitimate users who added a second fingerprint got stranded with 401 errors and could not re-register because the device was already registered, which returned 409. We fixed it with `KeyVersion` tracking and a `/devices/rekey` flow. It requires secondary verification, such as password plus a KYC check, rotates the public key, increments `KeyVersion`, and revokes all old sessions.

## 3. What I Enjoyed

I enjoyed designing Dynamic Linking for high-risk transfers of 25,000 PKR or more. The user's biometric signature cryptographically locks onto the exact receiver IBAN, amount, currency, and a single-use server nonce. This means an attacker can never alter the transfer details after the user approves them.

## 4. Leadership and Ownership

I replaced vulnerable SMS OTPs and heavy Redis session blocklists with a self-contained PostgreSQL plus 5-minute stateless JWT architecture. This allowed high-traffic read endpoints to verify tokens locally in microseconds, while sensitive actions were protected with hardware keys.

## 5. A Conflict and How We Resolved It

Product wanted zero biometric popups for a frictionless user experience, while Security wanted biometric step-up on every single transfer. We resolved this with a risk-tiered rule. Small everyday transfers run smoothly with the 5-minute device-bound token. Transfers above 25,000 PKR or transfers to new beneficiaries trigger a 403 `STEP_UP_REQUIRED` biometric challenge.

## 6. What I Would Do Differently

I applied a hard lesson from an earlier project, where 30-minute JWTs could not be revoked quickly when permissions changed. This time, I used 5-minute access tokens paired with revocable refresh-token families in PostgreSQL from day one.

## 7. Problem Solving

During integration testing, I caught a subtle bug. The 10-second parallel refresh grace window returned the child token's SHA-256 hash instead of the raw token. That caused the next refresh to double-hash the token and fail. I fixed it by storing `ReplacedByRawToken` on the parent row during rotation, so the next request receives the actual raw token.

## 8. Collaboration and Teamwork

I partnered with React Native engineers to build a single-flight 401 refresh queue. It combined parallel refresh calls into one request. We also built an automatic 403 `STEP_UP_REQUIRED` modal that signs the challenge and retries seamlessly, so the user experience stayed smooth.

## 9. Unclear or Changing Requirements

We turned a vague request to "add biometric login and 2FA" into concrete engineering rules. Private keys are hardware-locked and never leave the phone. Login nonces are single-use to prevent replays. A `/devices/rekey` recovery path handles users who change biometrics or phones.

## 10. Technical Decisions and Trade-offs

We chose 5-minute stateless JWTs plus PostgreSQL token families over 1-hour JWTs plus a Redis blocklist. This removed the Redis infrastructure and avoided adding a network lookup to 100% of read requests. It also bounded stolen access tokens to 5 minutes and caught refresh-token theft immediately through family revocation.

## 11. Testing and Quality

We wrote automated xUnit tests in `DeviceAuthSecurityTests.cs`. They proved that parallel refresh calls within 10 seconds returned the same valid raw child token. They proved that replaying a refresh token after 10 seconds revoked the entire `TokenFamily`. They proved that `/devices/rekey` incremented `KeyVersion` and invalidated old sessions. They also proved that dynamic step-up rejected signatures when the transfer amount was tampered with. All four security tests passed.

## 12. Result and Impact

The result was the elimination of 100% of false-positive logouts on app launch. We blocked SIM-swap and replay attacks with zero Redis overhead. We also verified all security edge cases with four out of four passing automated tests.

---

# Final Summary

All three features show the same pattern: a real production problem appears, the team traces it to its root cause, fixes it with a simple and reliable design, proves the fix with automated tests, and reports a clear result. Feature 1 is about ledger safety and internal transfer correctness. Feature 2 is about durable external money movement and reconciliation. Feature 3 is about device-bound trust and high-value step-up authentication. These stories are paraphrased in plain English so they are easier to understand and easier to speak about during interview preparation.
