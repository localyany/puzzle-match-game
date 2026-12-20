CREATE TRIGGER IF NOT EXISTS wallet_ledger_validate_before_insert
BEFORE INSERT ON wallet_ledger
BEGIN
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1
        FROM wallet_balances w
        WHERE w.telegram_user_id = NEW.telegram_user_id
          AND typeof(w.balance) = 'integer'
          AND typeof(w.version) = 'integer'
          AND typeof(NEW.delta) = 'integer'
          AND typeof(NEW.balance_after) = 'integer'
          AND typeof(NEW.version) = 'integer'
          AND typeof(w.balance + NEW.delta) = 'integer'
          AND NEW.version = w.version + 1
          AND NEW.balance_after = w.balance + NEW.delta
    ) THEN RAISE(ABORT, 'wallet ledger does not match current wallet state') END;
END;

CREATE TRIGGER IF NOT EXISTS wallet_ledger_apply_after_insert
AFTER INSERT ON wallet_ledger
BEGIN
    UPDATE wallet_balances
    SET balance = NEW.balance_after,
        version = NEW.version,
        updated_at = NEW.created_at
    WHERE telegram_user_id = NEW.telegram_user_id
      AND version = NEW.version - 1
      AND balance + NEW.delta = NEW.balance_after;

    SELECT CASE WHEN NOT EXISTS (
        SELECT 1
        FROM wallet_balances
        WHERE telegram_user_id = NEW.telegram_user_id
          AND balance = NEW.balance_after
          AND version = NEW.version
          AND updated_at = NEW.created_at
    ) THEN RAISE(ABORT, 'wallet balance update failed') END;
END;

CREATE TRIGGER IF NOT EXISTS wallet_validate_matched_payment_before_insert
BEFORE INSERT ON payments
WHEN NEW.status = 'matched'
BEGIN
    SELECT CASE WHEN NOT EXISTS (
        SELECT 1
        FROM orders o
        WHERE o.id = NEW.order_id
          AND o.id = NEW.referenced_order_id
          AND o.telegram_user_id = NEW.telegram_user_id
          AND o.currency = NEW.currency
          AND NEW.currency = 'XTR'
          AND o.price_stars = NEW.amount_stars
          AND o.status IN ('pending', 'paid', 'delivered')
          AND o.invoice_state = 'created'
          AND o.payment_id IS NULL
          AND CASE
                WHEN json_valid(o.grant_json) THEN
                    json_type(o.grant_json) = 'object'
                    AND json_type(o.grant_json, '$.type') = 'text'
                    AND json_extract(o.grant_json, '$.type') = 'coins'
                    AND json_type(o.grant_json, '$.amount') = 'integer'
                    AND json_extract(o.grant_json, '$.amount') > 0
                ELSE 0
              END
    ) THEN RAISE(ABORT, 'matched payment does not match a valid order') END;
END;

CREATE TRIGGER IF NOT EXISTS wallet_credit_after_matched_payment
AFTER INSERT ON payments
WHEN NEW.status = 'matched'
BEGIN
    UPDATE orders
    SET status = CASE WHEN status = 'pending' THEN 'paid' ELSE status END,
        paid_at = COALESCE(paid_at, NEW.received_at),
        payment_id = NEW.id
    WHERE id = NEW.order_id
      AND telegram_user_id = NEW.telegram_user_id
      AND status IN ('pending', 'paid', 'delivered')
      AND invoice_state = 'created'
      AND payment_id IS NULL;

    SELECT CASE WHEN NOT EXISTS (
        SELECT 1
        FROM orders
        WHERE id = NEW.order_id
          AND telegram_user_id = NEW.telegram_user_id
          AND payment_id = NEW.id
          AND status IN ('paid', 'delivered')
          AND paid_at IS NOT NULL
    ) THEN RAISE(ABORT, 'matched payment could not update its order') END;

    INSERT INTO wallet_balances (telegram_user_id, balance, version, updated_at)
    VALUES (NEW.telegram_user_id, 0, 0, NEW.received_at)
    ON CONFLICT (telegram_user_id) DO NOTHING;

    INSERT INTO wallet_ledger (
        telegram_user_id, delta, operation_type, source_type, source_id,
        balance_after, version, created_at
    )
    SELECT o.telegram_user_id,
           json_extract(o.grant_json, '$.amount'),
           'telegram_stars_purchase',
           'telegram_stars_order',
           o.id,
           w.balance + json_extract(o.grant_json, '$.amount'),
           w.version + 1,
           NEW.received_at
    FROM orders o
    JOIN wallet_balances w ON w.telegram_user_id = o.telegram_user_id
    WHERE o.id = NEW.order_id
      AND o.payment_id = NEW.id;

    SELECT CASE WHEN NOT EXISTS (
        SELECT 1
        FROM wallet_ledger
        WHERE telegram_user_id = NEW.telegram_user_id
          AND operation_type = 'telegram_stars_purchase'
          AND source_type = 'telegram_stars_order'
          AND source_id = NEW.order_id
          AND delta > 0
    ) THEN RAISE(ABORT, 'matched payment did not create its wallet credit') END;
END;
