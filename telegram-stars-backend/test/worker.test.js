import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import test from "node:test";
import worker from "../src/index.js";

const BOT_TOKEN = "123456:worker-test-token";
const WEBHOOK_SECRET = "worker-webhook-secret-test";

test("invoice retries reuse the saved URL and never repeat an uncertain Telegram call", async () => {
  const originalFetch = globalThis.fetch;
  const db = new FakeD1();
  let telegramCalls = 0;
  globalThis.fetch = async (_url, init) => {
    telegramCalls += 1;
    const body = JSON.parse(init.body);
    assert.equal(body.currency, "XTR");
    assert.equal(body.provider_token, "");
    assert.deepEqual(body.prices, [{ label: "150 coins", amount: 1 }]);
    return Response.json({ ok: true, result: "https://t.me/test-invoice" });
  };

  try {
    const initData = await makeInitData(BOT_TOKEN);
    const env = {
      BOT_TOKEN,
      ENABLE_INVOICES: "true",
      DB: db
    };
    const first = await createInvoiceRequest(initData, "invoice-key-000001", env);
    const second = await createInvoiceRequest(initData, "invoice-key-000001", env);

    assert.equal(first.status, 200);
    assert.equal(second.status, 200);
    assert.equal((await second.json()).invoiceUrl, "https://t.me/test-invoice");
    assert.equal(telegramCalls, 1);
  } finally {
    globalThis.fetch = originalFetch;
  }

  const uncertainDb = new FakeD1();
  let uncertainCalls = 0;
  globalThis.fetch = async () => {
    uncertainCalls += 1;
    throw new TypeError("simulated network failure");
  };
  try {
    const initData = await makeInitData(BOT_TOKEN);
    const env = {
      BOT_TOKEN,
      ENABLE_INVOICES: "true",
      DB: uncertainDb
    };
    const first = await createInvoiceRequest(initData, "invoice-key-000002", env);
    const retry = await createInvoiceRequest(initData, "invoice-key-000002", env);

    assert.equal(first.status, 502);
    assert.equal(retry.status, 409);
    assert.equal(uncertainCalls, 1);
    assert.equal([...uncertainDb.orders.values()][0].invoice_state, "unknown");
  } finally {
    globalThis.fetch = originalFetch;
  }
});

test("malformed successful-payment updates are durably recorded and deduplicated", async () => {
  const db = new FakeD1();
  const env = { WEBHOOK_SECRET, DB: db };

  const first = await worker.fetch(makeMalformedPaymentRequest(), env);
  const replay = await worker.fetch(makeMalformedPaymentRequest(), env);

  assert.equal(first.status, 200, await first.clone().text());
  assert.equal(replay.status, 200, await replay.clone().text());
  assert.equal(db.anomalies.size, 1);
  assert.equal(db.anomalies.get(55001).referencedOrderId, "order-test");
  assert.equal(db.anomalies.get(55001).telegramUserId, "12345");
});

test("a valid successful payment credits the wallet exactly once", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "wallet-first-order" });

  const response = await successfulPaymentRequest(db, {
    orderId: order.id,
    chargeId: "wallet-charge-first"
  });

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { ok: true });
  assert.equal(order.status, "paid");
  assert.ok(order.payment_id);
  assert.equal(db.payments.size, 1);
  assert.equal(db.wallets.get("12345").telegram_user_id, "12345");
  assert.equal(db.wallets.get("12345").balance, 150);
  assert.equal(db.wallets.get("12345").version, 1);
  const [ledgerEntry] = [...db.ledger.values()];
  assert.equal(ledgerEntry.telegram_user_id, "12345");
  assert.equal(ledgerEntry.delta, 150);
  assert.equal(ledgerEntry.operation_type, "telegram_stars_purchase");
  assert.equal(ledgerEntry.source_type, "telegram_stars_order");
  assert.equal(ledgerEntry.source_id, order.id);
  assert.equal(ledgerEntry.balance_after, 150);
  assert.equal(ledgerEntry.version, 1);
});

test("an identical successful-payment webhook does not credit Online Coins twice", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "wallet-duplicate-order" });
  const payment = {
    orderId: order.id,
    chargeId: "wallet-charge-duplicate",
    updateId: 55102
  };

  const first = await successfulPaymentRequest(db, payment);
  const replay = await successfulPaymentRequest(db, payment);

  assert.equal(first.status, 200);
  assert.equal(replay.status, 200);
  assert.equal(db.payments.size, 1);
  assert.equal(db.wallets.get("12345").balance, 150);
  assert.equal(db.wallets.get("12345").version, 1);
  assert.equal(db.ledger.size, 1);
  assert.equal(db.anomalies.size, 0);
});

test("webhook rejects a missing secret token header", async () => {
  const db = new FakeD1();
  const response = await worker.fetch(
    makeWebhookRequest({ update_id: 55201 }, undefined),
    { WEBHOOK_SECRET, DB: db }
  );

  assert.equal(response.status, 401);
  assert.deepEqual(await response.json(), { error: "Invalid webhook secret." });
  assert.equal(db.executedStatements.length, 0);
});

test("webhook rejects an incorrect secret token header", async () => {
  const db = new FakeD1();
  const response = await worker.fetch(
    makeWebhookRequest({ update_id: 55202 }, "incorrect-test-secret"),
    { WEBHOOK_SECRET, DB: db }
  );

  assert.equal(response.status, 401);
  assert.deepEqual(await response.json(), { error: "Invalid webhook secret." });
  assert.equal(db.executedStatements.length, 0);
});

test("webhook accepts a request with the configured secret token", async () => {
  const response = await worker.fetch(
    makeWebhookRequest({ update_id: 55203 }, WEBHOOK_SECRET),
    { WEBHOOK_SECRET, DB: new FakeD1() }
  );

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { ok: true });
});

test("a conflicting Telegram charge ID is recorded and cannot credit a second order", async () => {
  const db = new FakeD1();
  const originalOrder = seedOrder(db, { id: "wallet-original-order" });
  const conflictingOrder = seedOrder(db, {
    id: "wallet-conflicting-order",
    telegram_user_id: "54321",
    idempotency_key: "conflicting-order-key",
    product_id: "coins_400",
    grant_json: JSON.stringify({ type: "coins", amount: 400 }),
    price_stars: 2
  });

  const first = await successfulPaymentRequest(db, {
    orderId: originalOrder.id,
    chargeId: "reused-telegram-charge"
  });
  const conflict = await successfulPaymentRequest(db, {
    orderId: conflictingOrder.id,
    userId: 54321,
    chargeId: "reused-telegram-charge",
    amount: 2,
    updateId: 55103
  });

  assert.equal(first.status, 200);
  assert.equal(conflict.status, 200);
  assert.equal(db.payments.size, 1);
  assert.equal(db.payments.get("reused-telegram-charge").order_id, originalOrder.id);
  assert.equal(db.wallets.get("12345").balance, 150);
  assert.equal(db.wallets.has("54321"), false);
  assert.equal(db.ledger.size, 1);
  assert.equal(conflictingOrder.status, "pending");
  assert.equal(db.anomalies.get(55103).reason, "telegram_payment_charge_id_conflict");
});

test("two different purchases for one user serialize wallet versions without losing credits", async () => {
  const db = new FakeD1();
  const firstOrder = seedOrder(db, { id: "wallet-concurrent-150" });
  const secondOrder = seedOrder(db, {
    id: "wallet-concurrent-400",
    idempotency_key: "concurrent-order-key",
    product_id: "coins_400",
    grant_json: JSON.stringify({ type: "coins", amount: 400 }),
    price_stars: 2
  });

  const responses = await Promise.all([
    successfulPaymentRequest(db, {
      orderId: firstOrder.id,
      chargeId: "wallet-concurrent-charge-150",
      updateId: 55104
    }),
    successfulPaymentRequest(db, {
      orderId: secondOrder.id,
      chargeId: "wallet-concurrent-charge-400",
      amount: 2,
      updateId: 55105
    })
  ]);

  assert.deepEqual(responses.map((response) => response.status), [200, 200]);
  const wallet = db.wallets.get("12345");
  const ledger = [...db.ledger.values()].sort((left, right) => left.version - right.version);
  assert.equal(wallet.balance, 550);
  assert.equal(wallet.version, 2);
  assert.deepEqual(ledger.map((entry) => entry.version), [1, 2]);
  let runningBalance = 0;
  for (const entry of ledger) {
    runningBalance += entry.delta;
    assert.equal(entry.balance_after, runningBalance);
  }
  assert.equal(runningBalance, wallet.balance);
  assert.equal(firstOrder.status, "paid");
  assert.equal(secondOrder.status, "paid");
});

test("invalid payment currency, amount, order ownership, and payload never credit a wallet", async () => {
  const cases = [
    {
      name: "currency",
      orderId: "wallet-invalid-currency",
      payment: { currency: "USD" }
    },
    {
      name: "amount",
      orderId: "wallet-invalid-amount",
      payment: { amount: 2 }
    },
    {
      name: "ownership",
      orderId: "wallet-foreign-order",
      order: { telegram_user_id: "54321" },
      payment: {}
    },
    {
      name: "payload",
      orderId: "wallet-unknown-order",
      seed: false,
      payment: {}
    }
  ];

  for (const [index, scenario] of cases.entries()) {
    const db = new FakeD1();
    if (scenario.seed !== false) {
      seedOrder(db, {
        id: scenario.orderId,
        ...(scenario.order || {})
      });
    }
    const response = await successfulPaymentRequest(db, {
      orderId: scenario.orderId,
      chargeId: `invalid-payment-${scenario.name}`,
      updateId: 55110 + index,
      ...(scenario.payment || {})
    });

    assert.equal(response.status, 200, scenario.name);
    assert.equal(db.wallets.size, 0, scenario.name);
    assert.equal(db.ledger.size, 0, scenario.name);
    assert.equal([...db.payments.values()][0].status, "needs_review", scenario.name);
  }
});

test("a failed payment batch rolls back payment, order, wallet, and ledger changes", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "wallet-failed-batch-order" });
  db.failNextWalletCredit = true;

  const response = await successfulPaymentRequest(db, {
    orderId: order.id,
    chargeId: "wallet-failed-batch-charge",
    updateId: 55120
  });

  assert.equal(response.status, 500);
  assert.equal(db.payments.size, 0);
  assert.equal(db.findOrderById(order.id).status, "pending");
  assert.equal(db.findOrderById(order.id).payment_id, null);
  assert.equal(db.wallets.size, 0);
  assert.equal(db.ledger.size, 0);
  assert.equal(db.anomalies.get(55120).reason, "wallet_credit_batch_failed");
});

test("concurrent identical webhook deliveries produce one wallet credit", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "wallet-concurrent-replay-order" });
  const payment = {
    orderId: order.id,
    chargeId: "wallet-concurrent-replay-charge",
    updateId: 55121
  };

  const responses = await Promise.all([
    successfulPaymentRequest(db, payment),
    successfulPaymentRequest(db, payment)
  ]);

  assert.deepEqual(responses.map((response) => response.status), [200, 200]);
  assert.equal(db.payments.size, 1);
  assert.equal(db.wallets.get("12345").balance, 150);
  assert.equal(db.wallets.get("12345").version, 1);
  assert.equal(db.ledger.size, 1);
});

test("payment status returns the existing reward format for a paid order", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { status: "paid", paid_at: 1700000000 });
  const response = await paymentStatusRequest(order.id, db);

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    order: {
      orderId: order.id,
      productId: "coins_150",
      grant: { type: "coins", amount: 150 },
      currency: "XTR",
      priceStars: 1,
      status: "paid",
      invoiceState: "created",
      createdAt: 1699999900,
      paidAt: 1700000000,
      deliveredAt: null
    }
  });
});

test("payment status omits reward data for an unpaid order", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { status: "pending" });
  const response = await paymentStatusRequest(order.id, db);

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    order: {
      orderId: order.id,
      status: "pending"
    }
  });
});

test("payment status does not expose another Telegram user's order", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, {
    id: "foreign-order",
    telegram_user_id: "54321",
    status: "paid",
    paid_at: 1700000000
  });
  const response = await paymentStatusRequest(order.id, db);

  assert.equal(response.status, 404);
  assert.deepEqual(await response.json(), { error: "Order not found." });
});

test("payment status does not return a reward for an unknown order id", async () => {
  const db = new FakeD1();
  const response = await paymentStatusRequest("unknown-order", db);

  assert.equal(response.status, 404);
  assert.deepEqual(await response.json(), { error: "Order not found." });
});

test("repeated payment status requests preserve paid reward data until delivery acknowledgement", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { status: "paid", paid_at: 1700000000 });
  const firstResponse = await paymentStatusRequest(order.id, db);
  const secondResponse = await paymentStatusRequest(order.id, db);

  assert.equal(firstResponse.status, 200);
  assert.equal(secondResponse.status, 200);
  assert.deepEqual(await secondResponse.json(), await firstResponse.json());
  assert.equal(order.status, "paid");
  assert.equal(order.delivered_at, null);
});

test("acknowledge-delivery is idempotent and never re-credits Online Coins", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "acknowledge-wallet-order" });
  const payment = await successfulPaymentRequest(db, {
    orderId: order.id,
    chargeId: "acknowledge-wallet-charge",
    updateId: 55204
  });
  assert.equal(payment.status, 200);

  const walletBefore = cloneMap(db.wallets);
  const ledgerBefore = cloneMap(db.ledger);
  const paymentsBefore = cloneMap(db.payments);
  const first = await acknowledgeDeliveryRequest(order.id, db);
  const deliveredAt = order.delivered_at;
  const repeated = await acknowledgeDeliveryRequest(order.id, db);

  assert.equal(first.status, 200);
  assert.deepEqual(await first.json(), { orderId: order.id, status: "delivered" });
  assert.equal(repeated.status, 200);
  assert.deepEqual(await repeated.json(), { orderId: order.id, status: "delivered" });
  assert.equal(order.status, "delivered");
  assert.equal(order.delivered_at, deliveredAt);
  assert.deepEqual(db.wallets, walletBefore);
  assert.deepEqual(db.ledger, ledgerBefore);
  assert.deepEqual(db.payments, paymentsBefore);
});

test("acknowledge-delivery does not expose another user's order", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, {
    id: "foreign-acknowledge-order",
    status: "paid",
    paid_at: 1700000000
  });

  const response = await acknowledgeDeliveryRequest(order.id, db, 54321);

  assert.equal(response.status, 404);
  assert.deepEqual(await response.json(), { error: "Order not found." });
  assert.equal(order.status, "paid");
  assert.equal(order.delivered_at, null);
});

test("acknowledge-delivery rejects an unknown order ID", async () => {
  const response = await acknowledgeDeliveryRequest("missing-acknowledge-order", new FakeD1());

  assert.equal(response.status, 404);
  assert.deepEqual(await response.json(), { error: "Order not found." });
});

test("acknowledge-delivery rejects an order that is not paid", async () => {
  const db = new FakeD1();
  const order = seedOrder(db, { id: "unpaid-acknowledge-order", status: "pending" });

  const response = await acknowledgeDeliveryRequest(order.id, db);

  assert.equal(response.status, 409);
  assert.deepEqual(await response.json(), {
    error: "Order is not ready for delivery acknowledgement."
  });
  assert.equal(order.status, "pending");
  assert.equal(order.delivered_at, null);
});

test("wallet sync returns the authenticated user's current balance and version", async () => {
  const db = new FakeD1();
  db.wallets.set("12345", {
    telegram_user_id: "12345",
    balance: 150,
    version: 1
  });
  const initData = await makeInitData(BOT_TOKEN);

  const response = await walletSyncRequest(initData, db);

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    wallet: { balance: 150, version: 1 }
  });
});

test("wallet sync returns a zero snapshot when the user has no wallet row", async () => {
  const response = await walletSyncRequest(await makeInitData(BOT_TOKEN), new FakeD1());

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    wallet: { balance: 0, version: 0 }
  });
});

test("wallet sync returns only the balance belonging to each authenticated user", async () => {
  const db = new FakeD1();
  db.wallets.set("12345", { telegram_user_id: "12345", balance: 150, version: 1 });
  db.wallets.set("54321", { telegram_user_id: "54321", balance: 950, version: 7 });

  const firstUser = await walletSyncRequest(await makeInitData(BOT_TOKEN, 12345), db);
  const secondUser = await walletSyncRequest(await makeInitData(BOT_TOKEN, 54321), db);

  assert.equal(firstUser.status, 200);
  assert.deepEqual(await firstUser.json(), {
    wallet: { balance: 150, version: 1 }
  });
  assert.equal(secondUser.status, 200);
  assert.deepEqual(await secondUser.json(), {
    wallet: { balance: 950, version: 7 }
  });
});

test("wallet sync ignores a client-supplied telegram_user_id", async () => {
  const db = new FakeD1();
  db.wallets.set("12345", { telegram_user_id: "12345", balance: 150, version: 1 });
  db.wallets.set("54321", { telegram_user_id: "54321", balance: 950, version: 7 });

  const response = await walletSyncRequest(
    await makeInitData(BOT_TOKEN, 12345),
    db,
    "telegram_user_id=54321"
  );

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    wallet: { balance: 150, version: 1 }
  });
});

test("wallet sync rejects a missing Telegram initData header", async () => {
  const response = await walletSyncRequest(null, new FakeD1());

  assert.equal(response.status, 401);
  assert.deepEqual(await response.json(), {
    error: "Telegram init data is required in Authorization: tma <initData>."
  });
});

test("wallet sync rejects an invalid Telegram initData signature", async () => {
  const params = new URLSearchParams(await makeInitData(BOT_TOKEN));
  params.set("hash", "0".repeat(64));

  const response = await walletSyncRequest(params.toString(), new FakeD1());

  assert.equal(response.status, 401);
  assert.deepEqual(await response.json(), {
    error: "Telegram init data is invalid or expired."
  });
});

test("wallet sync rejects expired Telegram initData", async () => {
  const expiredAuthDate = Math.floor(Date.now() / 1000) - 3601;
  const initData = await makeInitData(BOT_TOKEN, 12345, expiredAuthDate);

  const response = await walletSyncRequest(initData, new FakeD1());

  assert.equal(response.status, 401);
  assert.deepEqual(await response.json(), {
    error: "Telegram init data is invalid or expired."
  });
});

test("wallet sync rejects negative, fractional, and unsafe after_version values", async () => {
  const initData = await makeInitData(BOT_TOKEN);

  for (const afterVersion of ["-1", "1.5", "9007199254740992"]) {
    const response = await walletSyncRequest(
      initData,
      new FakeD1(),
      `after_version=${encodeURIComponent(afterVersion)}`
    );

    assert.equal(response.status, 400, afterVersion);
    assert.deepEqual(await response.json(), {
      error: "after_version must be a non-negative safe integer."
    });
  }
});

test("wallet sync rejects repeated, empty, whitespace, and exponential after_version values", async () => {
  const initData = await makeInitData(BOT_TOKEN);

  for (const query of [
    "after_version=1&after_version=2",
    "after_version=",
    "after_version=%20",
    "after_version=1e3"
  ]) {
    const response = await walletSyncRequest(initData, new FakeD1(), query);

    assert.equal(response.status, 400, query);
    assert.deepEqual(await response.json(), {
      error: "after_version must be a non-negative safe integer."
    });
  }
});

test("wallet sync returns the current server snapshot when after_version is newer", async () => {
  const db = new FakeD1();
  db.wallets.set("12345", { telegram_user_id: "12345", balance: 550, version: 2 });

  const response = await walletSyncRequest(
    await makeInitData(BOT_TOKEN),
    db,
    "after_version=999999"
  );

  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), {
    wallet: { balance: 550, version: 2 }
  });
});

test("wallet sync rejects invalid D1 balance and version values without coercion", async () => {
  const invalidWallets = [
    { balance: null, version: 1 },
    { balance: undefined, version: 1 },
    { balance: "", version: 1 },
    { balance: "150", version: 1 },
    { balance: true, version: 1 },
    { balance: 1.5, version: 1 },
    { balance: 150, version: null },
    { balance: 150, version: undefined },
    { balance: 150, version: "" },
    { balance: 150, version: "1" },
    { balance: 150, version: false },
    { balance: 150, version: 1.5 },
    { balance: -1, version: 1 },
    { balance: 150, version: -1 },
    { balance: Number.MAX_SAFE_INTEGER + 1, version: 1 },
    { balance: 150, version: Number.MAX_SAFE_INTEGER + 1 }
  ];

  for (const wallet of invalidWallets) {
    const db = new FakeD1();
    db.wallets.set("12345", {
      telegram_user_id: "12345",
      ...wallet
    });
    const response = await walletSyncRequest(await makeInitData(BOT_TOKEN), db);

    assert.equal(response.status, 500, JSON.stringify(wallet));
    assert.deepEqual(await response.json(), {
      error: "The wallet snapshot contains invalid numeric values."
    });
  }
});

test("wallet sync executes only SELECT and leaves wallet tables unchanged", async () => {
  const db = new FakeD1();
  db.rejectNonSelectStatements = true;
  db.wallets.set("12345", { telegram_user_id: "12345", balance: 550, version: 2 });
  db.ledger.set("seed-ledger", {
    telegram_user_id: "12345",
    delta: 550,
    version: 2
  });
  db.walletOperations.set("12345:seed-operation", {
    telegram_user_id: "12345",
    operation_id: "seed-operation",
    balance_after: 550,
    wallet_version: 2
  });
  const before = db.snapshot();

  const response = await walletSyncRequest(await makeInitData(BOT_TOKEN), db);

  assert.equal(response.status, 200);
  assert.equal(db.executedStatements.length, 1);
  assert.equal(db.executedStatements[0].method, "first");
  assert.match(db.executedStatements[0].sql, /^\s*SELECT\b/i);
  assert.match(db.executedStatements[0].sql, /FROM wallet_balances/i);
  assert.deepEqual(db.executedStatements[0].values, ["12345"]);
  assert.deepEqual(db.wallets, before.wallets);
  assert.deepEqual(db.ledger, before.ledger);
  assert.deepEqual(db.walletOperations, before.walletOperations);
});

function makeMalformedPaymentRequest() {
  return new Request("https://worker.test/webhook", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-Telegram-Bot-Api-Secret-Token": WEBHOOK_SECRET
    },
    body: JSON.stringify({
      update_id: 55001,
      message: {
        from: { id: 12345 },
        successful_payment: { invoice_payload: "order-test" }
      }
    })
  });
}

function makeWebhookRequest(update, secretHeader) {
  const headers = { "Content-Type": "application/json" };
  if (secretHeader !== undefined) {
    headers["X-Telegram-Bot-Api-Secret-Token"] = secretHeader;
  }
  return new Request("https://worker.test/webhook", {
    method: "POST",
    headers,
    body: JSON.stringify(update)
  });
}

async function successfulPaymentRequest(db, overrides) {
  const {
    orderId,
    userId = 12345,
    chargeId,
    providerChargeId = "provider-charge-test",
    currency = "XTR",
    amount = 1,
    updateId = 55100
  } = overrides;
  return worker.fetch(
    new Request("https://worker.test/webhook", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        "X-Telegram-Bot-Api-Secret-Token": WEBHOOK_SECRET
      },
      body: JSON.stringify({
        update_id: updateId,
        message: {
          from: { id: userId },
          successful_payment: {
            invoice_payload: orderId,
            telegram_payment_charge_id: chargeId,
            provider_payment_charge_id: providerChargeId,
            currency,
            total_amount: amount
          }
        }
      })
    }),
    { WEBHOOK_SECRET, DB: db }
  );
}

async function createInvoiceRequest(initData, idempotencyKey, env) {
  return worker.fetch(
    new Request("https://worker.test/create-invoice", {
      method: "POST",
      headers: {
        Authorization: `tma ${initData}`,
        "Content-Type": "application/json"
      },
      body: JSON.stringify({
        productId: "coins_150",
        idempotencyKey,
        priceStars: 999999,
        grant: { amount: 999999 }
      })
    }),
    env
  );
}

async function paymentStatusRequest(orderId, db) {
  const initData = await makeInitData(BOT_TOKEN);
  return worker.fetch(
    new Request(`https://worker.test/payment-status?order_id=${encodeURIComponent(orderId)}`, {
      headers: { Authorization: `tma ${initData}` }
    }),
    { BOT_TOKEN, DB: db }
  );
}

async function acknowledgeDeliveryRequest(orderId, db, userId = 12345) {
  const initData = await makeInitData(BOT_TOKEN, userId);
  return worker.fetch(
    new Request("https://worker.test/acknowledge-delivery", {
      method: "POST",
      headers: {
        Authorization: `tma ${initData}`,
        "Content-Type": "application/json"
      },
      body: JSON.stringify({ orderId })
    }),
    { BOT_TOKEN, DB: db }
  );
}

async function walletSyncRequest(initData, db, query = "") {
  const headers = {};
  if (initData !== null) {
    headers.Authorization = `tma ${initData}`;
  }
  const search = query ? `?${query}` : "";
  return worker.fetch(
    new Request(`https://worker.test/wallet/sync${search}`, { headers }),
    { BOT_TOKEN, DB: db }
  );
}

function seedOrder(db, overrides = {}) {
  const order = {
    id: "payment-status-order",
    telegram_user_id: "12345",
    idempotency_key: "payment-status-key",
    product_id: "coins_150",
    grant_json: JSON.stringify({ type: "coins", amount: 150 }),
    currency: "XTR",
    price_stars: 1,
    status: "pending",
    invoice_state: "created",
    created_at: 1699999900,
    paid_at: null,
    delivered_at: null,
    payment_id: null,
    ...overrides
  };
  db.orders.set(`${order.telegram_user_id}:${order.idempotency_key}`, order);
  return order;
}

async function makeInitData(
  botToken,
  userId = 12345,
  authDateSeconds = Math.floor(Date.now() / 1000)
) {
  const authDate = String(authDateSeconds);
  const user = JSON.stringify({ id: userId, first_name: "Test" });
  const fields = [
    ["auth_date", authDate],
    ["query_id", "worker-query"],
    ["user", user]
  ];
  const dataCheckString = fields
    .slice()
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([key, value]) => `${key}=${value}`)
    .join("\n");
  // Independent reference signing: secret_key = HMAC_SHA256(key="WebAppData", message=botToken).
  const secretKey = createHmac("sha256", "WebAppData").update(botToken).digest();
  const hash = createHmac("sha256", secretKey).update(dataCheckString).digest("hex");
  const params = new URLSearchParams(fields);
  params.set("hash", hash);
  return params.toString();
}

class FakeD1 {
  constructor() {
    this.orders = new Map();
    this.anomalies = new Map();
    this.payments = new Map();
    this.wallets = new Map();
    this.ledger = new Map();
    this.walletOperations = new Map();
    this.executedStatements = [];
    this.rejectNonSelectStatements = false;
    this.failNextWalletCredit = false;
    this.batchTail = Promise.resolve();
  }

  prepare(sql) {
    const database = this;
    let values = [];
    return {
      bind(...bindings) {
        values = bindings;
        return this;
      },
      async run() {
        database.recordStatement("run", sql, values);
        return database.run(sql, values);
      },
      async first() {
        database.recordStatement("first", sql, values);
        return database.first(sql, values);
      }
    };
  }

  recordStatement(method, sql, values) {
    this.executedStatements.push({
      method,
      sql,
      values: [...values]
    });
    if (
      this.rejectNonSelectStatements &&
      (!/^\s*SELECT\b/i.test(sql) || /\b(?:INSERT|UPDATE|DELETE|REPLACE)\b/i.test(sql))
    ) {
      throw new Error("Non-SELECT statement attempted during read-only test.");
    }
  }

  async batch(statements) {
    const previousBatch = this.batchTail;
    let releaseBatch;
    this.batchTail = new Promise((resolve) => {
      releaseBatch = resolve;
    });
    await previousBatch;

    const snapshot = this.snapshot();
    try {
      const results = [];
      for (const statement of statements) {
        results.push(await statement.run());
      }
      return results;
    } catch (error) {
      this.restore(snapshot);
      throw error;
    } finally {
      releaseBatch();
    }
  }

  async run(sql, values) {
    if (sql.includes("INSERT INTO orders")) {
      const [id, userId, key, productId, grantJson, priceStars, createdAt, expiresAt] = values;
      const index = `${userId}:${key}`;
      if (!this.orders.has(index)) {
        this.orders.set(index, {
          id,
          telegram_user_id: userId,
          idempotency_key: key,
          product_id: productId,
          grant_json: grantJson,
          currency: "XTR",
          price_stars: priceStars,
          status: "pending",
          created_at: createdAt,
          expires_at: expiresAt,
          invoice_state: "not_started",
          invoice_url: null,
          paid_at: null,
          delivered_at: null,
          payment_id: null
        });
        return { meta: { changes: 1 } };
      }
      return { meta: { changes: 0 } };
    }

    if (sql.includes("INSERT INTO webhook_anomalies")) {
      const [
        updateId,
        orderId,
        userId,
        chargeId,
        providerChargeId,
        currency,
        amount,
        reason,
        receivedAt
      ] = values;
      if (!this.anomalies.has(updateId)) {
        this.anomalies.set(updateId, {
          referencedOrderId: orderId,
          telegramUserId: userId,
          telegramPaymentChargeId: chargeId,
          providerPaymentChargeId: providerChargeId,
          currency,
          amountStars: amount,
          reason,
          receivedAt
        });
        return { meta: { changes: 1 } };
      }
      return { meta: { changes: 0 } };
    }

    if (sql.includes("INSERT INTO payments")) {
      return this.insertPayment(sql, values);
    }

    if (sql.includes("UPDATE orders SET status = 'delivered'")) {
      const [deliveredAt, orderId, userId] = values;
      const order = this.findOrderById(orderId);
      if (
        !order ||
        order.telegram_user_id !== userId ||
        order.status !== "paid"
      ) {
        return { meta: { changes: 0 } };
      }
      order.status = "delivered";
      order.delivered_at = deliveredAt;
      return { meta: { changes: 1 } };
    }

    const orderId = values[values.length - 1];
    const order = this.findOrderById(orderId);
    if (!order) {
      return { meta: { changes: 0 } };
    }
    if (sql.includes("SET invoice_state = 'creating'")) {
      if (order.invoice_state !== "not_started") {
        return { meta: { changes: 0 } };
      }
      order.invoice_state = "creating";
      order.invoice_attempted_at = values[0];
      return { meta: { changes: 1 } };
    }
    if (sql.includes("SET invoice_url = ?, invoice_state = 'created'")) {
      order.invoice_url = values[0];
      order.invoice_state = "created";
      return { meta: { changes: 1 } };
    }
    if (sql.includes("SET invoice_state = 'unknown'")) {
      order.invoice_state = "unknown";
      return { meta: { changes: 1 } };
    }
    throw new Error(`Unexpected SQL in test: ${sql}`);
  }

  async first(sql, values) {
    if (sql.includes("FROM orders") && sql.includes("idempotency_key")) {
      return this.orders.get(`${values[0]}:${values[1]}`) || null;
    }
    if (sql.includes("FROM orders") && sql.includes("id = ? AND telegram_user_id = ?")) {
      const [orderId, userId] = values;
      const order = this.findOrderById(orderId);
      return order?.telegram_user_id === userId ? order : null;
    }
    if (sql.includes("FROM orders") && sql.includes("WHERE id = ?")) {
      return this.findOrderById(values[0]);
    }
    if (sql.includes("FROM payments") && sql.includes("telegram_payment_charge_id = ?")) {
      return this.payments.get(values[0]) || null;
    }
    if (sql.includes("FROM payments") && sql.includes("order_id = ?")) {
      return [...this.payments.values()].find((payment) => payment.order_id === values[0]) || null;
    }
    if (sql.includes("FROM wallet_ledger") && sql.includes("ORDER BY version DESC")) {
      return [...this.ledger.values()]
        .filter((entry) => entry.telegram_user_id === values[0])
        .sort((left, right) => right.version - left.version)[0] || null;
    }
    if (sql.includes("FROM wallet_ledger") && sql.includes("source_id = ?")) {
      if (sql.includes("source_type = 'telegram_stars_order'")) {
        return this.ledger.get(`telegram_stars_order:${values[0]}`) || null;
      }
      return this.ledger.get(`${values[0]}:${values[1]}`) || null;
    }
    if (sql.includes("FROM wallet_balances")) {
      return this.wallets.get(values[0]) || null;
    }
    if (sql.includes("FROM webhook_anomalies") && sql.includes("telegram_update_id = ?")) {
      const anomaly = this.anomalies.get(values[0]);
      return anomaly
        ? {
            referenced_order_id: anomaly.referencedOrderId,
            telegram_user_id: anomaly.telegramUserId,
            telegram_payment_charge_id: anomaly.telegramPaymentChargeId,
            provider_payment_charge_id: anomaly.providerPaymentChargeId,
            currency: anomaly.currency,
            amount_stars: anomaly.amountStars,
            reason: anomaly.reason
          }
        : null;
    }
    throw new Error(`Unexpected query in test: ${sql}`);
  }

  insertPayment(sql, values) {
    const isMatched = sql.includes("'matched'");
    const [
      id,
      orderId,
      referencedOrderId,
      userId,
      chargeId,
      providerChargeId,
      currency,
      amount,
      receivedAt
    ] = values;
    if (this.payments.has(chargeId)) {
      throw new Error("SQLITE_CONSTRAINT_UNIQUE: payment charge already exists");
    }

    const payment = {
      id,
      order_id: orderId,
      referenced_order_id: referencedOrderId,
      telegram_user_id: userId,
      telegram_payment_charge_id: chargeId,
      provider_payment_charge_id: providerChargeId,
      currency,
      amount_stars: amount,
      status: isMatched ? "matched" : "needs_review",
      received_at: receivedAt
    };

    if (!isMatched) {
      this.payments.set(chargeId, payment);
      return { meta: { changes: 1 } };
    }

    const order = this.findOrderById(orderId);
    if (
      !order ||
      order.id !== referencedOrderId ||
      order.telegram_user_id !== userId ||
      order.currency !== currency ||
      currency !== "XTR" ||
      order.price_stars !== amount ||
      !["pending", "paid", "delivered"].includes(order.status) ||
      order.invoice_state !== "created" ||
      order.payment_id !== null
    ) {
      throw new Error("SQLITE_CONSTRAINT_TRIGGER: matched payment does not match order");
    }

    let grant;
    try {
      grant = JSON.parse(order.grant_json);
    } catch {
      throw new Error("SQLITE_CONSTRAINT_TRIGGER: invalid order grant");
    }
    if (
      !grant ||
      Array.isArray(grant) ||
      grant.type !== "coins" ||
      !Number.isSafeInteger(grant.amount) ||
      grant.amount <= 0
    ) {
      throw new Error("SQLITE_CONSTRAINT_TRIGGER: invalid order grant");
    }

    const sourceKey = `telegram_stars_order:${order.id}`;
    if (
      [...this.payments.values()].some((existing) => existing.order_id === orderId) ||
      this.ledger.has(sourceKey)
    ) {
      throw new Error("SQLITE_CONSTRAINT_UNIQUE: order payment or ledger source exists");
    }

    this.payments.set(chargeId, payment);
    order.status = order.status === "pending" ? "paid" : order.status;
    order.paid_at = order.paid_at || receivedAt;
    order.payment_id = id;

    let wallet = this.wallets.get(userId);
    if (!wallet) {
      wallet = {
        telegram_user_id: userId,
        balance: 0,
        version: 0,
        updated_at: receivedAt
      };
      this.wallets.set(userId, wallet);
    }
    if (this.failNextWalletCredit) {
      this.failNextWalletCredit = false;
      throw new Error("SQLITE_CONSTRAINT_TRIGGER: simulated wallet ledger failure");
    }

    const ledgerEntry = {
      telegram_user_id: userId,
      delta: grant.amount,
      operation_type: "telegram_stars_purchase",
      source_type: "telegram_stars_order",
      source_id: order.id,
      balance_after: wallet.balance + grant.amount,
      version: wallet.version + 1,
      created_at: receivedAt
    };
    this.ledger.set(sourceKey, ledgerEntry);
    wallet.balance = ledgerEntry.balance_after;
    wallet.version = ledgerEntry.version;
    wallet.updated_at = receivedAt;
    return { meta: { changes: 1 } };
  }

  findOrderById(orderId) {
    return [...this.orders.values()].find((order) => order.id === orderId) || null;
  }

  snapshot() {
    return {
      orders: cloneMap(this.orders),
      anomalies: cloneMap(this.anomalies),
      payments: cloneMap(this.payments),
      wallets: cloneMap(this.wallets),
      ledger: cloneMap(this.ledger),
      walletOperations: cloneMap(this.walletOperations)
    };
  }

  restore(snapshot) {
    this.orders = snapshot.orders;
    this.anomalies = snapshot.anomalies;
    this.payments = snapshot.payments;
    this.wallets = snapshot.wallets;
    this.ledger = snapshot.ledger;
    this.walletOperations = snapshot.walletOperations;
  }
}

function cloneMap(map) {
  return new Map([...map].map(([key, value]) => [key, { ...value }]));
}
