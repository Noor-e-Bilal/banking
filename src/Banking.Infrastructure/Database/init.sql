-- Complete PostgreSQL DDL + Append-Only Immutability Triggers + Check Constraints

CREATE TABLE IF NOT EXISTS accounts (
    account_id      UUID PRIMARY KEY,
    owner_id        UUID NOT NULL,
    account_type    VARCHAR(32) NOT NULL,
    currency        CHAR(3) NOT NULL,
    ledger_balance  BIGINT NOT NULL DEFAULT 0,
    pending_holds   BIGINT NOT NULL DEFAULT 0,
    overdraft_limit BIGINT NOT NULL DEFAULT 0 CHECK (overdraft_limit >= 0),
    status          VARCHAR(16) NOT NULL DEFAULT 'ACTIVE',
    version         BIGINT NOT NULL DEFAULT 1,
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT chk_available_balance_non_negative CHECK ((ledger_balance - pending_holds + overdraft_limit) >= 0)
);

CREATE TABLE IF NOT EXISTS journal_transactions (
    transaction_id  UUID PRIMARY KEY,
    idempotency_key VARCHAR(128) NOT NULL UNIQUE,
    reference_type  VARCHAR(32) NOT NULL,
    reversed_tx_id  UUID NULL REFERENCES journal_transactions(transaction_id),
    narrative       TEXT NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS ledger_entries (
    entry_id        UUID PRIMARY KEY,
    transaction_id  UUID NOT NULL REFERENCES journal_transactions(transaction_id),
    account_id      UUID NOT NULL REFERENCES accounts(account_id),
    direction       VARCHAR(6) NOT NULL CHECK (direction IN ('DEBIT', 'CREDIT')),
    amount          BIGINT NOT NULL CHECK (amount > 0),
    currency        CHAR(3) NOT NULL,
    value_date      DATE NOT NULL DEFAULT CURRENT_DATE,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_ledger_entries_account_date ON ledger_entries(account_id, created_at DESC);

CREATE OR REPLACE FUNCTION prevent_ledger_mutation() RETURNS TRIGGER AS $$
BEGIN
    RAISE EXCEPTION 'ledger_entries is append-only; UPDATE and DELETE are forbidden';
END;
$$ LANGUAGE plpgsql;

DROP TRIGGER IF EXISTS trg_immutable_ledger_entries ON ledger_entries;
CREATE TRIGGER trg_immutable_ledger_entries
BEFORE UPDATE OR DELETE ON ledger_entries
FOR EACH ROW EXECUTE FUNCTION prevent_ledger_mutation();

CREATE TABLE IF NOT EXISTS idempotency_keys (
    idempotency_key VARCHAR(128) PRIMARY KEY,
    request_hash    CHAR(64) NOT NULL,
    status          VARCHAR(16) NOT NULL,
    response_code   INT NULL,
    response_body   JSONB NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS external_transfers (
    transfer_id          UUID PRIMARY KEY,
    idempotency_key      VARCHAR(128) NOT NULL UNIQUE,
    end_to_end_id        VARCHAR(64) NOT NULL UNIQUE,
    sender_account_id    UUID NOT NULL REFERENCES accounts(account_id),
    beneficiary_iban     VARCHAR(34) NOT NULL,
    beneficiary_bank_bic VARCHAR(16) NOT NULL,
    amount               BIGINT NOT NULL CHECK (amount > 0),
    fee                  BIGINT NOT NULL DEFAULT 0 CHECK (fee >= 0),
    currency             CHAR(3) NOT NULL,
    state                VARCHAR(24) NOT NULL,
    rail_reference       VARCHAR(128) NULL,
    failure_reason       TEXT NULL,
    inquiry_attempts     INT NOT NULL DEFAULT 0,
    next_inquiry_at      TIMESTAMPTZ NULL,
    created_at           TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at           TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS outbox_events (
    event_id        UUID PRIMARY KEY,
    aggregate_type  VARCHAR(64) NOT NULL,
    aggregate_id    UUID NOT NULL,
    event_type      VARCHAR(64) NOT NULL,
    payload_json    JSONB NOT NULL,
    status          VARCHAR(16) NOT NULL,
    retry_count     INT NOT NULL DEFAULT 0,
    next_attempt_at TIMESTAMPTZ NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    published_at    TIMESTAMPTZ NULL
);

CREATE TABLE IF NOT EXISTS rail_inbox_events (
    inbox_id          UUID PRIMARY KEY,
    rail_id           VARCHAR(32) NOT NULL,
    external_event_id VARCHAR(128) NOT NULL,
    end_to_end_id     VARCHAR(64) NOT NULL,
    event_type        VARCHAR(32) NOT NULL,
    raw_payload       JSONB NOT NULL,
    received_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT uq_rail_inbox_event UNIQUE (rail_id, external_event_id)
);

CREATE TABLE IF NOT EXISTS reconciliation_breaks (
    break_id        UUID PRIMARY KEY,
    settlement_date DATE NOT NULL,
    end_to_end_id   VARCHAR(64) NOT NULL,
    break_type      VARCHAR(32) NOT NULL,
    internal_amount BIGINT NULL,
    rail_amount     BIGINT NULL,
    currency        CHAR(3) NOT NULL,
    status          VARCHAR(16) NOT NULL,
    assigned_owner  VARCHAR(64) NOT NULL,
    resolution_notes TEXT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    resolved_at     TIMESTAMPTZ NULL
);

CREATE TABLE IF NOT EXISTS user_devices (
    device_id      UUID PRIMARY KEY,
    user_id        UUID NOT NULL,
    platform       VARCHAR(16) NOT NULL,
    public_key_pem TEXT NOT NULL,
    key_version    INT NOT NULL DEFAULT 1,
    key_status     VARCHAR(24) NOT NULL,
    registered_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at     TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS auth_challenges (
    challenge_id UUID PRIMARY KEY,
    device_id    UUID NOT NULL REFERENCES user_devices(device_id),
    nonce        VARCHAR(128) NOT NULL,
    expires_at   TIMESTAMPTZ NOT NULL,
    consumed     BOOLEAN NOT NULL DEFAULT FALSE
);

CREATE TABLE IF NOT EXISTS token_families (
    family_id         UUID PRIMARY KEY,
    user_id           UUID NOT NULL,
    device_id         UUID NOT NULL REFERENCES user_devices(device_id),
    key_version       INT NOT NULL,
    revoked           BOOLEAN NOT NULL DEFAULT FALSE,
    revocation_reason TEXT NULL,
    created_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    revoked_at        TIMESTAMPTZ NULL
);

CREATE TABLE IF NOT EXISTS refresh_tokens (
    token_id              UUID PRIMARY KEY,
    family_id             UUID NOT NULL REFERENCES token_families(family_id),
    token_hash            CHAR(64) NOT NULL UNIQUE,
    parent_token_id       UUID NULL,
    replaced_by_raw_token TEXT NULL,
    used_at               TIMESTAMPTZ NULL,
    expires_at            TIMESTAMPTZ NOT NULL,
    created_at            TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS step_up_challenges (
    challenge_id          UUID PRIMARY KEY,
    user_id               UUID NOT NULL,
    device_id             UUID NOT NULL REFERENCES user_devices(device_id),
    action_type           VARCHAR(32) NOT NULL,
    target_id             VARCHAR(128) NOT NULL,
    amount_minor_units    BIGINT NOT NULL,
    nonce                 VARCHAR(128) NOT NULL,
    expected_payload_hash CHAR(64) NOT NULL,
    expires_at            TIMESTAMPTZ NOT NULL,
    consumed              BOOLEAN NOT NULL DEFAULT FALSE
);
