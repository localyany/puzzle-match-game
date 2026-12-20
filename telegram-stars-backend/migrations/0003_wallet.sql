PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS wallet_balances (
    telegram_user_id TEXT PRIMARY KEY NOT NULL,
    balance INTEGER NOT NULL DEFAULT 0 CHECK (balance >= 0),
    version INTEGER NOT NULL DEFAULT 0 CHECK (version >= 0),
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS wallet_ledger (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    telegram_user_id TEXT NOT NULL
        REFERENCES wallet_balances(telegram_user_id) ON UPDATE RESTRICT ON DELETE RESTRICT,
    delta INTEGER NOT NULL CHECK (delta != 0),
    operation_type TEXT NOT NULL,
    source_type TEXT NOT NULL,
    source_id TEXT NOT NULL,
    balance_after INTEGER NOT NULL CHECK (balance_after >= 0),
    version INTEGER NOT NULL CHECK (version > 0),
    created_at INTEGER NOT NULL,
    UNIQUE (source_type, source_id),
    UNIQUE (telegram_user_id, version)
);

CREATE INDEX IF NOT EXISTS idx_wallet_ledger_user_history
    ON wallet_ledger (telegram_user_id, version, id);

CREATE TRIGGER IF NOT EXISTS wallet_ledger_prevent_update
BEFORE UPDATE ON wallet_ledger
BEGIN
    SELECT RAISE(ABORT, 'wallet_ledger is append-only');
END;

CREATE TRIGGER IF NOT EXISTS wallet_ledger_prevent_delete
BEFORE DELETE ON wallet_ledger
BEGIN
    SELECT RAISE(ABORT, 'wallet_ledger is append-only');
END;

CREATE TABLE IF NOT EXISTS wallet_operations (
    telegram_user_id TEXT NOT NULL
        REFERENCES wallet_balances(telegram_user_id) ON UPDATE RESTRICT ON DELETE RESTRICT,
    operation_id TEXT NOT NULL,
    operation_type TEXT NOT NULL,
    request_hash TEXT NOT NULL,
    result_status TEXT NOT NULL,
    balance_after INTEGER CHECK (balance_after IS NULL OR balance_after >= 0),
    wallet_version INTEGER CHECK (wallet_version IS NULL OR wallet_version >= 0),
    created_at INTEGER NOT NULL,
    UNIQUE (telegram_user_id, operation_id)
);
