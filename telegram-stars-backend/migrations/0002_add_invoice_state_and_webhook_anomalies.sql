PRAGMA foreign_keys = ON;

ALTER TABLE orders ADD COLUMN invoice_state TEXT NOT NULL DEFAULT 'not_started'
    CHECK (invoice_state IN ('not_started', 'creating', 'created', 'unknown'));
ALTER TABLE orders ADD COLUMN invoice_attempted_at INTEGER;

-- Для уже существующих заказов:
-- invoice_url есть => счёт точно создан => 'created';
-- invoice_url нет => нельзя доказать, что createInvoiceLink не вызывался => 'unknown'
UPDATE orders
SET invoice_state = CASE
        WHEN invoice_url IS NOT NULL THEN 'created'
        ELSE 'unknown'
    END,
    invoice_attempted_at = NULL;

CREATE TABLE IF NOT EXISTS webhook_anomalies (
    telegram_update_id INTEGER PRIMARY KEY,
    referenced_order_id TEXT,
    telegram_user_id TEXT,
    telegram_payment_charge_id TEXT,
    provider_payment_charge_id TEXT,
    currency TEXT,
    amount_stars INTEGER,
    reason TEXT NOT NULL,
    received_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_webhook_anomalies_charge
    ON webhook_anomalies (telegram_payment_charge_id);
