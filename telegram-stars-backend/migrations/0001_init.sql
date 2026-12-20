PRAGMA foreign_keys = ON;

CREATE TABLE IF NOT EXISTS orders (
    id TEXT PRIMARY KEY,
    telegram_user_id TEXT NOT NULL,
    idempotency_key TEXT NOT NULL,
    product_id TEXT NOT NULL,
    grant_json TEXT NOT NULL,
    currency TEXT NOT NULL CHECK (currency = 'XTR'),
    price_stars INTEGER NOT NULL CHECK (price_stars > 0),
    status TEXT NOT NULL CHECK (status IN ('pending', 'paid', 'delivered')),
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    invoice_url TEXT,
    invoice_lease_until INTEGER,
    paid_at INTEGER,
    delivered_at INTEGER,
    payment_id TEXT,
    UNIQUE (telegram_user_id, idempotency_key)
);

CREATE TABLE IF NOT EXISTS payments (
    id TEXT PRIMARY KEY,
    order_id TEXT UNIQUE REFERENCES orders(id),
    referenced_order_id TEXT NOT NULL,
    telegram_user_id TEXT NOT NULL,
    telegram_payment_charge_id TEXT NOT NULL UNIQUE,
    provider_payment_charge_id TEXT NOT NULL DEFAULT '',
    currency TEXT NOT NULL,
    amount_stars INTEGER NOT NULL CHECK (amount_stars > 0),
    status TEXT NOT NULL CHECK (status IN ('matched', 'needs_review')),
    received_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_orders_user_status_paid
    ON orders (telegram_user_id, status, paid_at);

CREATE INDEX IF NOT EXISTS idx_payments_user_received
    ON payments (telegram_user_id, received_at);
