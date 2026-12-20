const MAX_BODY_BYTES = 16 * 1024;
const MAX_INIT_DATA_LENGTH = 16 * 1024;
const DEFAULT_INIT_DATA_MAX_AGE_SECONDS = 60 * 60;
const DEFAULT_ORDER_TTL_SECONDS = 30 * 60;
const FUTURE_AUTH_DATE_SKEW_SECONDS = 60;

export const PRODUCTS = Object.freeze({
  coins_150: Object.freeze({
    title: "150 coins",
    description: "Test pack: 150 game coins",
    priceStars: 1,
    grant: Object.freeze({ type: "coins", amount: 150 })
  }),
  coins_400: Object.freeze({
    title: "400 coins",
    description: "Test pack: 400 game coins",
    priceStars: 2,
    grant: Object.freeze({ type: "coins", amount: 400 })
  }),
  coins_950: Object.freeze({
    title: "950 coins",
    description: "Test pack: 950 game coins",
    priceStars: 3,
    grant: Object.freeze({ type: "coins", amount: 950 })
  }),
  coins_1200: Object.freeze({
    title: "1200 coins",
    description: "Test pack: 1200 game coins",
    priceStars: 5,
    grant: Object.freeze({ type: "coins", amount: 1200 })
  }),
  coins_3600: Object.freeze({
    title: "3600 coins",
    description: "Test pack: 3600 game coins",
    priceStars: 8,
    grant: Object.freeze({ type: "coins", amount: 3600 })
  })
});

export async function verifyTelegramInitData(
  initData,
  botToken,
  maxAgeSeconds = DEFAULT_INIT_DATA_MAX_AGE_SECONDS,
  nowSeconds = Math.floor(Date.now() / 1000)
) {
  if (
    typeof initData !== "string" ||
    initData.length === 0 ||
    initData.length > MAX_INIT_DATA_LENGTH ||
    !botToken
  ) {
    throw new Error("Missing Telegram init data or bot token.");
  }

  const params = new URLSearchParams(initData);
  const values = new Map();
  for (const [key, value] of params) {
    if (values.has(key)) {
      throw new Error("Duplicate Telegram init data field.");
    }
    values.set(key, value);
  }

  const receivedHash = values.get("hash");
  const authDate = Number(values.get("auth_date"));
  const userJson = values.get("user");
  if (
    !receivedHash ||
    !/^[a-f0-9]{64}$/i.test(receivedHash) ||
    !Number.isSafeInteger(authDate) ||
    !userJson
  ) {
    throw new Error("Invalid Telegram init data.");
  }

  if (
    authDate > nowSeconds + FUTURE_AUTH_DATE_SKEW_SECONDS ||
    nowSeconds - authDate > maxAgeSeconds
  ) {
    throw new Error("Telegram init data is expired or not yet valid.");
  }

  let user;
  try {
    user = JSON.parse(userJson);
  } catch {
    throw new Error("Invalid Telegram user data.");
  }
  if (!Number.isSafeInteger(user?.id) || user.id <= 0) {
    throw new Error("Telegram user ID is missing or invalid.");
  }

  const dataCheckString = [...values.entries()]
    .filter(([key]) => key !== "hash")
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([key, value]) => `${key}=${value}`)
    .join("\n");

  // Telegram Web Apps: secret_key = HMAC_SHA256(key="WebAppData", message=bot_token).
  const secretKey = await hmacSha256(utf8("WebAppData"), utf8(botToken));
  const calculatedHash = toHex(await hmacSha256(secretKey, utf8(dataCheckString)));
  if (!constantTimeEqual(calculatedHash, receivedHash.toLowerCase())) {
    throw new Error("Telegram init data signature is invalid.");
  }

  return { userId: String(user.id), authDate };
}

export default {
  async fetch(request, env) {
    const origin = request.headers.get("Origin");
    const allowedOrigins = parseAllowedOrigins(env.ALLOWED_ORIGINS);
    if (origin && !allowedOrigins.includes(origin)) {
      return jsonResponse({ error: "Origin is not allowed." }, 403);
    }

    if (request.method === "OPTIONS") {
      return new Response(null, {
        status: 204,
        headers: corsHeaders(origin)
      });
    }

    const url = new URL(request.url);
    const path = url.pathname.replace(/\/+$/, "") || "/";

    try {
      if (request.method === "POST" && path === "/create-invoice") {
        return withCors(await createInvoice(request, env), origin);
      }
      if (request.method === "POST" && path === "/webhook") {
        return withCors(await handleWebhook(request, env), origin);
      }
      if (request.method === "GET" && path === "/payment-status") {
        return withCors(await getPaymentStatus(request, env, url), origin);
      }
      if (request.method === "GET" && path === "/wallet/sync") {
        return withCors(await getWalletSync(request, env, url), origin);
      }
      if (request.method === "POST" && path === "/acknowledge-delivery") {
        return withCors(await acknowledgeDelivery(request, env), origin);
      }
      return withCors(jsonResponse({ error: "Not found." }, 404), origin);
    } catch (error) {
      const status = error instanceof HttpError ? error.status : 500;
      if (!(error instanceof HttpError)) {
        console.error("Request failed.");
      }
      return withCors(
        jsonResponse(
          { error: error instanceof HttpError ? error.message : "Internal server error." },
          status
        ),
        origin
      );
    }
  }
};

async function createInvoice(request, env) {
  if (env.ENABLE_INVOICES !== "true") {
    throw new HttpError(503, "Invoice creation is disabled for this deployment.");
  }
  const identity = await requireTelegramIdentity(request, env);
  const body = await readJsonBody(request);
  const productId = body.productId;
  const idempotencyKey = body.idempotencyKey;
  const product = PRODUCTS[productId];
  if (!product) {
    throw new HttpError(400, "Unknown product.");
  }
  if (
    typeof idempotencyKey !== "string" ||
    !/^[A-Za-z0-9_-]{16,80}$/.test(idempotencyKey)
  ) {
    throw new HttpError(400, "A 16-80 character idempotencyKey is required.");
  }

  const orderId = crypto.randomUUID();
  const now = Math.floor(Date.now() / 1000);
  const ttl = positiveInteger(env.ORDER_TTL_SECONDS, DEFAULT_ORDER_TTL_SECONDS);
  const expiresAt = now + ttl;

  await env.DB.prepare(
    `INSERT INTO orders (
       id, telegram_user_id, idempotency_key, product_id, grant_json,
       currency, price_stars, status, created_at, expires_at
     ) VALUES (?, ?, ?, ?, ?, 'XTR', ?, 'pending', ?, ?)
     ON CONFLICT (telegram_user_id, idempotency_key) DO NOTHING`
  )
    .bind(
      orderId,
      identity.userId,
      idempotencyKey,
      productId,
      JSON.stringify(product.grant),
      product.priceStars,
      now,
      expiresAt
    )
    .run();

  const order = await env.DB.prepare(
    `SELECT id, product_id, status, invoice_state, invoice_url
     FROM orders
     WHERE telegram_user_id = ? AND idempotency_key = ?`
  )
    .bind(identity.userId, idempotencyKey)
    .first();

  if (!order || order.product_id !== productId) {
    throw new HttpError(409, "Idempotency key is already associated with another product.");
  }
  if (order.status !== "pending") {
    throw new HttpError(409, "This order is no longer payable.");
  }
  if (order.invoice_url) {
    return jsonResponse({ orderId: order.id, invoiceUrl: order.invoice_url });
  }

  if (order.invoice_state !== "not_started") {
    return jsonResponse(
      {
        error: "Invoice creation was already attempted; do not retry it.",
        orderId: order.id,
        invoiceState: order.invoice_state,
        retrySameKey: false
      },
      409
    );
  }

  const attempt = await env.DB.prepare(
    `UPDATE orders
     SET invoice_state = 'creating', invoice_attempted_at = ?
     WHERE id = ? AND status = 'pending' AND invoice_url IS NULL
       AND invoice_state = 'not_started'`
  )
    .bind(now, order.id)
    .run();
  if (attempt.meta?.changes !== 1) {
    return jsonResponse(
      {
        error: "Invoice creation is already in progress.",
        orderId: order.id,
        invoiceState: "creating",
        retrySameKey: false
      },
      409
    );
  }

  try {
    const invoiceUrl = await telegramApi(env, "createInvoiceLink", {
      title: product.title,
      description: product.description,
      payload: order.id,
      provider_token: "",
      currency: "XTR",
      prices: [{ label: product.title, amount: product.priceStars }]
    });

    if (typeof invoiceUrl !== "string" || !invoiceUrl.startsWith("https://")) {
      throw new Error("Telegram returned an invalid invoice URL.");
    }

    const savedInvoice = await env.DB.prepare(
      `UPDATE orders
       SET invoice_url = ?, invoice_state = 'created'
       WHERE id = ? AND status = 'pending' AND invoice_state = 'creating'`
    )
      .bind(invoiceUrl, order.id)
      .run();
    if (savedInvoice.meta?.changes !== 1) {
      throw new Error("Invoice URL could not be persisted.");
    }

    return jsonResponse({ orderId: order.id, invoiceUrl });
  } catch (error) {
    try {
      await env.DB.prepare(
        `UPDATE orders SET invoice_state = 'unknown'
         WHERE id = ? AND invoice_state = 'creating' AND invoice_url IS NULL`
      )
        .bind(order.id)
        .run();
    } catch {
      console.error("Could not persist the invoice creation outcome.");
    }
    console.error("Telegram invoice creation failed.");
    return jsonResponse(
      {
        error:
          "Invoice creation outcome is unknown. Do not retry this order; check its status or contact support.",
        orderId: order.id,
        invoiceState: "unknown",
        retrySameKey: false
      },
      502
    );
  }
}

async function handleWebhook(request, env) {
  if (!env.WEBHOOK_SECRET) {
    throw new HttpError(503, "Webhook secret is not configured.");
  }
  const receivedSecret = request.headers.get("X-Telegram-Bot-Api-Secret-Token") || "";
  if (!constantTimeEqual(receivedSecret, env.WEBHOOK_SECRET)) {
    throw new HttpError(401, "Invalid webhook secret.");
  }

  const update = await readJsonBody(request);
  if (update.pre_checkout_query) {
    await handlePreCheckout(update.pre_checkout_query, env);
  } else if (update.message?.successful_payment) {
    await recordSuccessfulPayment(update, update.message, update.message.successful_payment, env);
  }
  return jsonResponse({ ok: true });
}

async function handlePreCheckout(query, env) {
  const orderId = query.invoice_payload;
  const userId = Number.isSafeInteger(query.from?.id) ? String(query.from.id) : "";
  let order = null;
  if (typeof orderId === "string" && userId) {
    order = await env.DB.prepare(
      `SELECT telegram_user_id, currency, price_stars, status, invoice_state, expires_at
       FROM orders WHERE id = ?`
    )
      .bind(orderId)
      .first();
  }

  const valid =
    order &&
    order.telegram_user_id === userId &&
    order.currency === query.currency &&
    order.price_stars === query.total_amount &&
    order.status === "pending" &&
    order.invoice_state === "created" &&
    order.expires_at > Math.floor(Date.now() / 1000);

  await telegramApi(env, "answerPreCheckoutQuery", {
    pre_checkout_query_id: query.id,
    ok: Boolean(valid),
    ...(valid
      ? {}
      : { error_message: "This invoice is invalid or expired. Please create a new order." })
  });
}

async function recordSuccessfulPayment(update, message, payment, env) {
  const orderId = payment.invoice_payload;
  const userId = Number.isSafeInteger(message.from?.id) ? String(message.from.id) : "";
  const chargeId = payment.telegram_payment_charge_id;
  const rawProviderChargeId = payment.provider_payment_charge_id;
  const providerChargeId =
    typeof rawProviderChargeId === "string" ? rawProviderChargeId : "";
  const currency = payment.currency;
  const amount = payment.total_amount;
  if (
    typeof orderId !== "string" ||
    orderId.length === 0 ||
    orderId.length > 64 ||
    !userId ||
    typeof chargeId !== "string" ||
    chargeId.length === 0 ||
    chargeId.length > 512 ||
    (rawProviderChargeId !== undefined &&
      (typeof rawProviderChargeId !== "string" || rawProviderChargeId.length > 512)) ||
    typeof currency !== "string" ||
    currency.length > 8 ||
    !Number.isSafeInteger(amount) ||
    amount <= 0
  ) {
    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "invalid_successful_payment_fields"
    );
    console.error("Malformed successful Telegram payment stored for review.");
    return;
  }

  const incoming = {
    orderId,
    userId,
    chargeId,
    providerChargeId,
    currency,
    amount
  };
  const existingPayment = await findPaymentByChargeId(env.DB, chargeId);
  if (existingPayment) {
    await handleExistingPayment(existingPayment, incoming, update, message, payment, env);
    return;
  }

  const order = await env.DB.prepare(
    `SELECT id, telegram_user_id, grant_json, currency, price_stars, status,
            invoice_state, payment_id
     FROM orders WHERE id = ?`
  )
    .bind(orderId)
    .first();
  const orderPayment = order ? await findPaymentByOrderId(env.DB, orderId) : null;
  const grant = order ? parseStoredCoinGrant(order.grant_json) : null;
  const orderMatchesPayment =
    order &&
    order.telegram_user_id === userId &&
    order.currency === currency &&
    currency === "XTR" &&
    order.price_stars === amount &&
    ["pending", "paid", "delivered"].includes(order.status) &&
    order.invoice_state === "created" &&
    order.payment_id === null &&
    !orderPayment &&
    grant !== null;

  if (!orderMatchesPayment) {
    if (order && order.payment_id !== null && !orderPayment) {
      await recordPaymentAnomaly(
        update,
        message,
        payment,
        env,
        "order_payment_reference_conflict"
      );
    }
    await recordNeedsReviewPayment(incoming, update, message, payment, env);
    return;
  }

  const now = Math.floor(Date.now() / 1000);
  const paymentId = crypto.randomUUID();
  try {
    const results = await env.DB.batch([
      env.DB.prepare(
        `INSERT INTO payments (
           id, order_id, referenced_order_id, telegram_user_id,
           telegram_payment_charge_id, provider_payment_charge_id,
           currency, amount_stars, status, received_at
         ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, 'matched', ?)`
      ).bind(
        paymentId,
        orderId,
        orderId,
        userId,
        chargeId,
        providerChargeId,
        currency,
        amount,
        now
      )
    ]);
    if (results.length !== 1 || results[0]?.meta?.changes !== 1) {
      throw new Error("Matched payment batch did not insert exactly one payment.");
    }
  } catch (error) {
    const paymentByCharge = await findPaymentByChargeId(env.DB, chargeId);
    if (paymentByCharge) {
      await handleExistingPayment(paymentByCharge, incoming, update, message, payment, env);
      return;
    }

    const paymentByOrder = await findPaymentByOrderId(env.DB, orderId);
    if (paymentByOrder) {
      await recordNeedsReviewPayment(incoming, update, message, payment, env);
      return;
    }

    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "wallet_credit_batch_failed"
    );
    throw new HttpError(500, "Payment and wallet credit could not be committed.");
  }
}

async function findPaymentByChargeId(db, chargeId) {
  return db.prepare(
    `SELECT id, order_id, referenced_order_id, telegram_user_id,
            telegram_payment_charge_id, provider_payment_charge_id,
            currency, amount_stars, status
     FROM payments WHERE telegram_payment_charge_id = ?`
  )
    .bind(chargeId)
    .first();
}

async function findPaymentByOrderId(db, orderId) {
  return db.prepare(
    `SELECT id, order_id, referenced_order_id, telegram_user_id,
            telegram_payment_charge_id, provider_payment_charge_id,
            currency, amount_stars, status
     FROM payments WHERE order_id = ?`
  )
    .bind(orderId)
    .first();
}

async function handleExistingPayment(existing, incoming, update, message, payment, env) {
  const samePayment =
    existing.referenced_order_id === incoming.orderId &&
    existing.telegram_user_id === incoming.userId &&
    existing.telegram_payment_charge_id === incoming.chargeId &&
    existing.provider_payment_charge_id === incoming.providerChargeId &&
    existing.currency === incoming.currency &&
    existing.amount_stars === incoming.amount;

  if (!samePayment) {
    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "telegram_payment_charge_id_conflict"
    );
    return;
  }

  if (existing.status === "needs_review" && existing.order_id === null) {
    return;
  }
  if (existing.status !== "matched" || existing.order_id !== incoming.orderId) {
    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "telegram_payment_charge_id_conflict"
    );
    return;
  }

  if (!(await hasConsistentWalletCredit(env.DB, existing))) {
    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "matched_payment_wallet_credit_missing_or_inconsistent"
    );
    throw new HttpError(500, "Recorded payment has no consistent wallet credit.");
  }
}

async function hasConsistentWalletCredit(db, payment) {
  const order = await db.prepare(
    `SELECT id, telegram_user_id, grant_json, currency, price_stars, status, payment_id
     FROM orders WHERE id = ?`
  )
    .bind(payment.order_id)
    .first();
  if (
    !order ||
    order.telegram_user_id !== payment.telegram_user_id ||
    order.currency !== payment.currency ||
    order.price_stars !== payment.amount_stars ||
    order.payment_id !== payment.id ||
    !["paid", "delivered"].includes(order.status)
  ) {
    return false;
  }

  const grant = parseStoredCoinGrant(order.grant_json);
  const ledger = await db.prepare(
    `SELECT telegram_user_id, delta, operation_type, source_type, source_id,
            balance_after, version
     FROM wallet_ledger
     WHERE source_type = 'telegram_stars_order' AND source_id = ?`
  )
    .bind(order.id)
    .first();
  const wallet = await db.prepare(
    `SELECT telegram_user_id, balance, version
     FROM wallet_balances WHERE telegram_user_id = ?`
  )
    .bind(payment.telegram_user_id)
    .first();
  const latestLedger = await db.prepare(
    `SELECT version, balance_after
     FROM wallet_ledger
     WHERE telegram_user_id = ?
     ORDER BY version DESC
     LIMIT 1`
  )
    .bind(payment.telegram_user_id)
    .first();

  return Boolean(
    grant &&
      ledger &&
      wallet &&
      latestLedger &&
      ledger.telegram_user_id === payment.telegram_user_id &&
      ledger.delta === grant.amount &&
      ledger.operation_type === "telegram_stars_purchase" &&
      ledger.source_id === order.id &&
      ledger.version <= wallet.version &&
      latestLedger.version === wallet.version &&
      latestLedger.balance_after === wallet.balance
  );
}

function parseStoredCoinGrant(grantJson) {
  let grant;
  try {
    grant = JSON.parse(grantJson);
  } catch {
    return null;
  }
  if (
    !grant ||
    typeof grant !== "object" ||
    Array.isArray(grant) ||
    grant.type !== "coins" ||
    !Number.isSafeInteger(grant.amount) ||
    grant.amount <= 0
  ) {
    return null;
  }
  return grant;
}

async function recordNeedsReviewPayment(incoming, update, message, payment, env) {
  const paymentId = crypto.randomUUID();
  const now = Math.floor(Date.now() / 1000);
  try {
    const results = await env.DB.batch([
      env.DB.prepare(
        `INSERT INTO payments (
           id, order_id, referenced_order_id, telegram_user_id,
           telegram_payment_charge_id, provider_payment_charge_id,
           currency, amount_stars, status, received_at
         ) VALUES (?, NULL, ?, ?, ?, ?, ?, ?, 'needs_review', ?)`
      ).bind(
        paymentId,
        incoming.orderId,
        incoming.userId,
        incoming.chargeId,
        incoming.providerChargeId,
        incoming.currency,
        incoming.amount,
        now
      )
    ]);
    if (results.length !== 1 || results[0]?.meta?.changes !== 1) {
      throw new Error("Unmatched payment batch did not insert exactly one payment.");
    }
    console.error("Successful Telegram payment requires manual review.");
  } catch (error) {
    const existing = await findPaymentByChargeId(env.DB, incoming.chargeId);
    if (existing) {
      await handleExistingPayment(existing, incoming, update, message, payment, env);
      return;
    }
    await recordPaymentAnomaly(
      update,
      message,
      payment,
      env,
      "needs_review_payment_persistence_failed"
    );
    throw new HttpError(500, "Payment requiring review could not be persisted.");
  }
}

async function recordPaymentAnomaly(update, message, payment, env, reason) {
  const updateId = update.update_id;
  if (!Number.isSafeInteger(updateId) || updateId < 0) {
    throw new HttpError(500, "Malformed payment update has no valid Telegram update_id.");
  }

  const userId = Number.isSafeInteger(message.from?.id) ? String(message.from.id) : null;
  const orderId =
    typeof payment.invoice_payload === "string" && payment.invoice_payload.length <= 64
      ? payment.invoice_payload
      : null;
  const chargeId =
    typeof payment.telegram_payment_charge_id === "string" &&
    payment.telegram_payment_charge_id.length <= 512
      ? payment.telegram_payment_charge_id
      : null;
  const providerChargeId =
    typeof payment.provider_payment_charge_id === "string" &&
    payment.provider_payment_charge_id.length <= 512
      ? payment.provider_payment_charge_id
      : null;
  const currency =
    typeof payment.currency === "string" && payment.currency.length <= 8
      ? payment.currency
      : null;
  const amount =
    Number.isSafeInteger(payment.total_amount) && payment.total_amount > 0
      ? payment.total_amount
      : null;

  const result = await env.DB.prepare(
    `INSERT INTO webhook_anomalies (
       telegram_update_id, referenced_order_id, telegram_user_id,
       telegram_payment_charge_id, provider_payment_charge_id,
       currency, amount_stars, reason, received_at
     ) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
     ON CONFLICT (telegram_update_id) DO NOTHING`
  )
    .bind(
      updateId,
      orderId,
      userId,
      chargeId,
      providerChargeId,
      currency,
      amount,
      reason,
      Math.floor(Date.now() / 1000)
    )
    .run();
  if (result.meta?.changes === 1) {
    return;
  }

  const existing = await env.DB.prepare(
    `SELECT referenced_order_id, telegram_user_id, telegram_payment_charge_id,
            provider_payment_charge_id, currency, amount_stars, reason
     FROM webhook_anomalies WHERE telegram_update_id = ?`
  )
    .bind(updateId)
    .first();
  if (
    !existing ||
    existing.referenced_order_id !== orderId ||
    existing.telegram_user_id !== userId ||
    existing.telegram_payment_charge_id !== chargeId ||
    existing.provider_payment_charge_id !== providerChargeId ||
    existing.currency !== currency ||
    existing.amount_stars !== amount ||
    existing.reason !== reason
  ) {
    throw new HttpError(500, "Conflicting webhook anomaly could not be recorded.");
  }
}

async function getPaymentStatus(request, env, url) {
  const identity = await requireTelegramIdentity(request, env);
  const orderId = url.searchParams.get("order_id");
  if (orderId) {
    const order = await env.DB.prepare(
      `SELECT id, product_id, grant_json, currency, price_stars, status, invoice_state,
              created_at, paid_at, delivered_at
       FROM orders WHERE id = ? AND telegram_user_id = ?`
    )
      .bind(orderId, identity.userId)
      .first();
    if (!order) {
      throw new HttpError(404, "Order not found.");
    }
    if (order.status === "paid") {
      return jsonResponse({ order: serializeOrder(order) });
    }
    return jsonResponse({
      order: {
        orderId: order.id,
        status: order.status
      }
    });
  }

  const result = await env.DB.prepare(
    `SELECT id, product_id, grant_json, currency, price_stars, status, invoice_state,
            created_at, paid_at, delivered_at
     FROM orders
     WHERE telegram_user_id = ? AND status = 'paid'
     ORDER BY paid_at ASC`
  )
    .bind(identity.userId)
    .all();
  return jsonResponse({ orders: (result.results || []).map(serializeOrder) });
}

async function getWalletSync(request, env, url) {
  const identity = await requireTelegramIdentity(request, env);
  const afterVersions = url.searchParams.getAll("after_version");
  if (
    afterVersions.length > 1 ||
    (afterVersions.length === 1 &&
      (!/^\d+$/.test(afterVersions[0]) ||
        !Number.isSafeInteger(Number(afterVersions[0])))
    )
  ) {
    throw new HttpError(400, "after_version must be a non-negative safe integer.");
  }

  const wallet = await env.DB.prepare(
    `SELECT balance, version
     FROM wallet_balances
     WHERE telegram_user_id = ?`
  )
    .bind(identity.userId)
    .first();

  if (!wallet) {
    return jsonResponse({ wallet: { balance: 0, version: 0 } });
  }

  const { balance, version } = wallet;
  if (
    typeof balance !== "number" ||
    !Number.isSafeInteger(balance) ||
    balance < 0 ||
    typeof version !== "number" ||
    !Number.isSafeInteger(version) ||
    version < 0
  ) {
    throw new HttpError(500, "The wallet snapshot contains invalid numeric values.");
  }

  return jsonResponse({ wallet: { balance, version } });
}

async function acknowledgeDelivery(request, env) {
  const identity = await requireTelegramIdentity(request, env);
  const body = await readJsonBody(request);
  if (typeof body.orderId !== "string" || body.orderId.length > 64) {
    throw new HttpError(400, "A valid orderId is required.");
  }

  const order = await env.DB.prepare(
    `SELECT status FROM orders WHERE id = ? AND telegram_user_id = ?`
  )
    .bind(body.orderId, identity.userId)
    .first();
  if (!order) {
    throw new HttpError(404, "Order not found.");
  }
  if (order.status === "paid") {
    await env.DB.prepare(
      `UPDATE orders SET status = 'delivered', delivered_at = ?
       WHERE id = ? AND telegram_user_id = ? AND status = 'paid'`
    )
      .bind(Math.floor(Date.now() / 1000), body.orderId, identity.userId)
      .run();
  } else if (order.status !== "delivered") {
    throw new HttpError(409, "Order is not ready for delivery acknowledgement.");
  }
  return jsonResponse({ orderId: body.orderId, status: "delivered" });
}

async function requireTelegramIdentity(request, env) {
  const header = request.headers.get("Authorization") || "";
  const match = /^tma (.+)$/.exec(header);
  if (!match) {
    throw new HttpError(401, "Telegram init data is required in Authorization: tma <initData>.");
  }

  const maxAge = positiveInteger(
    env.INIT_DATA_MAX_AGE_SECONDS,
    DEFAULT_INIT_DATA_MAX_AGE_SECONDS
  );
  try {
    return await verifyTelegramInitData(match[1], env.BOT_TOKEN, maxAge);
  } catch {
    throw new HttpError(401, "Telegram init data is invalid or expired.");
  }
}

async function telegramApi(env, method, parameters) {
  if (!env.BOT_TOKEN) {
    throw new HttpError(503, "Bot token is not configured.");
  }
  const response = await fetch(`https://api.telegram.org/bot${env.BOT_TOKEN}/${method}`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(parameters)
  });
  let result;
  try {
    result = await response.json();
  } catch {
    throw new Error("Telegram API returned invalid JSON.");
  }
  if (!response.ok || result?.ok !== true) {
    throw new Error("Telegram API request failed.");
  }
  return result.result;
}

async function readJsonBody(request) {
  const contentLength = Number(request.headers.get("Content-Length") || 0);
  if (contentLength > MAX_BODY_BYTES) {
    throw new HttpError(413, "Request body is too large.");
  }
  const text = await request.text();
  if (utf8(text).length > MAX_BODY_BYTES) {
    throw new HttpError(413, "Request body is too large.");
  }
  try {
    const body = JSON.parse(text);
    if (!body || typeof body !== "object" || Array.isArray(body)) {
      throw new Error("Expected a JSON object.");
    }
    return body;
  } catch {
    throw new HttpError(400, "Request body must be a JSON object.");
  }
}

function serializeOrder(order) {
  let grant;
  try {
    grant = JSON.parse(order.grant_json);
  } catch {
    grant = null;
  }
  return {
    orderId: order.id,
    productId: order.product_id,
    grant,
    currency: order.currency,
    priceStars: order.price_stars,
    status: order.status,
    invoiceState: order.invoice_state,
    createdAt: order.created_at,
    paidAt: order.paid_at,
    deliveredAt: order.delivered_at
  };
}

function parseAllowedOrigins(value) {
  return (value || "")
    .split(",")
    .map((origin) => origin.trim())
    .filter(Boolean);
}

function corsHeaders(origin) {
  const headers = new Headers({
    "Access-Control-Allow-Methods": "GET, POST, OPTIONS",
    "Access-Control-Allow-Headers":
      "Authorization, Content-Type, X-Telegram-Bot-Api-Secret-Token",
    "Access-Control-Max-Age": "600",
    Vary: "Origin"
  });
  if (origin) {
    headers.set("Access-Control-Allow-Origin", origin);
  }
  return headers;
}

function withCors(response, origin) {
  if (origin) {
    response.headers.set("Access-Control-Allow-Origin", origin);
    response.headers.set("Vary", "Origin");
  }
  return response;
}

function jsonResponse(body, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      "Content-Type": "application/json; charset=utf-8",
      "Cache-Control": "no-store",
      "X-Content-Type-Options": "nosniff"
    }
  });
}

function positiveInteger(value, fallback) {
  const parsed = Number(value);
  return Number.isSafeInteger(parsed) && parsed > 0 ? parsed : fallback;
}

async function hmacSha256(keyBytes, messageBytes) {
  const key = await crypto.subtle.importKey(
    "raw",
    keyBytes,
    { name: "HMAC", hash: "SHA-256" },
    false,
    ["sign"]
  );
  return new Uint8Array(await crypto.subtle.sign("HMAC", key, messageBytes));
}

function utf8(value) {
  return new TextEncoder().encode(value);
}

function toHex(bytes) {
  return [...bytes].map((byte) => byte.toString(16).padStart(2, "0")).join("");
}

function constantTimeEqual(left, right) {
  const leftBytes = utf8(left);
  const rightBytes = utf8(right);
  let difference = leftBytes.length ^ rightBytes.length;
  const maxLength = Math.max(leftBytes.length, rightBytes.length);
  for (let index = 0; index < maxLength; index += 1) {
    difference |= (leftBytes[index] || 0) ^ (rightBytes[index] || 0);
  }
  return difference === 0;
}

class HttpError extends Error {
  constructor(status, message) {
    super(message);
    this.status = status;
  }
}
