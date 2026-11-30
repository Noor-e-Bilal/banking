# Banking Features — STAR Method Interview Narratives (One Feature at a Time)

This document explains all three banking features using the STAR interview method and organizes each one at a time so it can be spoken about clearly during interview preparation.

## Feature 1 — Double-Entry Ledger & Atomic Idempotent Internal Transfers

For the internal transfer feature, the situation was that money movement is the highest safety write path in the banking engine and the design had to protect against negative balances, unbalanced journals, mutated ledger entries, replayed idempotency keys, and deadlocks. The task was to implement an atomic, idempotent internal transfer that creates a balanced double entry journal, enforces overdraft, and keeps ledger writes append only. In the action, the controller required an idempotency key and the service computed a payload hash, claimed the idempotency record, locked accounts in sorted order with for update, checked the sender with ensure can debit, built the debit and credit lines, created the balanced journal, and saved and committed within one transaction. In the result, the implementation was proven by balanced journal tests, overdraft tests, idempotency conflict tests, and immutability tests, and the full test suite passed.

## Feature 2 — External Transfer Lifecycle, Transactional Outbox, Chaos Rail Simulator & Daily Reconciliation

For the external transfer feature, the situation was that interbank money movement could not be committed to the ledger and published to the rail in one database transaction, so the design needed an outbox, a state machine, duplicate handling, timeout handling, backoff, and reconciliation. The task was to design a crash safe external transfer lifecycle that was durable, idempotent, auditable, and reconcilable. In the action, the controller stepped up above a threshold, the service reserved funds and wrote an outbox event, the relay claimed pending events with for update skip locked, handled timeouts by moving the transfer to unknown with backoff, handled rejects by reversing the journal, and used the external transfer state machine. In the result, chaos tests covered webhook signature validation, out of order settlement, duplicate webhook handling, timeout handling, and reconciliation, and all of those tests passed.

## Feature 3 — Device-Bound Asymmetric Auth (ECDSA P-256), Rotating Token Families & Dynamic-Linked Step-Up

For the device bound auth feature, the situation was that stateless access tokens and refresh tokens had to be bound to a device hardware key, refresh reuse had to be detected, and high value transfers needed step up authentication. The task was to implement device bound ECDSA P-256 authentication, rotating refresh token families, and dynamic linked step up. In the action, the auth controller exposed register, challenge, login, refresh, and rekey endpoints, the device auth service verified signatures and rotated tokens, the crypto verifier minted short lived tokens, and the client used webcrypto and single flight refresh. In the result, device auth tests covered parallel refresh, replay after grace, rekey, and tampered step up, and all of those tests passed.

## One-Feature-At-a-Time STAR Cheat Sheet

The cheat sheet organizes the interview story feature by feature, with the internal transfer feature anchored on atomic idempotency, balanced journaling, and append only ledger behavior, the external transfer feature anchored on outbox and reconciliation, and the device auth feature anchored on device bound keys and step up.

## How to Tell the Interviewer What a Feature Is Using STAR

When explaining a feature, one can tell the interviewer the situation, the task, the action, and the result in plain English, using exact methods, state transitions, and tests as evidence.
