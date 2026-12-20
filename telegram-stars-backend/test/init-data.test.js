import assert from "node:assert/strict";
import { createHmac } from "node:crypto";
import test from "node:test";
import { PRODUCTS, verifyTelegramInitData } from "../src/index.js";

const BOT_TOKEN = "123456:local-test-token";
const NOW = 1_800_000_000;

// Fixed vector computed independently of src/index.js with Node.js crypto.createHmac:
// secret_key = HMAC_SHA256(key="WebAppData", message=bot_token), then
// hash = HMAC_SHA256(key=secret_key, message=data_check_string).
const VECTOR_BOT_TOKEN = "123456:TEST_ONLY_bot_token_not_real";
const VECTOR_AUTH_DATE = NOW - 30;
const VECTOR_HASH = "6abb704f1b7163dcfe14c78c1036ea2e64e2585380e6f7483b6a6b59820f87d9";
const VECTOR_INIT_DATA =
  "auth_date=1799999970&query_id=AAHdF6IQAAAAAN0XohDhrOrc&user=%7B%22id%22%3A987654321%2C%22first_name%22%3A%22Test%22%2C%22username%22%3A%22test_user%22%7D&hash=6abb704f1b7163dcfe14c78c1036ea2e64e2585380e6f7483b6a6b59820f87d9";
const VECTOR_OLD_SWAPPED_HMAC_HASH = "3ad4aef64ef97cb8e15d51bbc8ac77da2eff0f324b688d14edb3c04d0f0e5fd2";

test("accepts an independently computed Telegram initData test vector", async () => {
  const identity = await verifyTelegramInitData(
    VECTOR_INIT_DATA,
    VECTOR_BOT_TOKEN,
    3600,
    NOW
  );
  assert.deepEqual(identity, { userId: "987654321", authDate: VECTOR_AUTH_DATE });
});

test("rejects a signature produced with the old swapped HMAC argument order", async () => {
  const oldSignatureInitData = VECTOR_INIT_DATA.replace(
    VECTOR_HASH,
    VECTOR_OLD_SWAPPED_HMAC_HASH
  );
  await assert.rejects(
    verifyTelegramInitData(oldSignatureInitData, VECTOR_BOT_TOKEN, 3600, NOW),
    /signature is invalid/
  );
});

test("accepts a correctly signed, fresh initData value", async () => {
  const initData = makeInitData({
    auth_date: String(NOW - 30),
    query_id: "query-test",
    user: JSON.stringify({ id: 987654321, first_name: "Test" })
  });

  const identity = await verifyTelegramInitData(initData, BOT_TOKEN, 3600, NOW);
  assert.deepEqual(identity, { userId: "987654321", authDate: NOW - 30 });
});

test("rejects an invalid signature", async () => {
  const invalid = new URLSearchParams(VECTOR_INIT_DATA);
  invalid.set("hash", "0".repeat(64));
  await assert.rejects(
    verifyTelegramInitData(invalid.toString(), VECTOR_BOT_TOKEN, 3600, NOW),
    /signature is invalid/
  );
});

test("rejects initData whose user was modified after signing", async () => {
  const initData = makeInitData({
    auth_date: String(NOW - 30),
    query_id: "query-test",
    user: JSON.stringify({ id: 987654321 })
  });
  const tampered = new URLSearchParams(initData);
  tampered.set("user", JSON.stringify({ id: 1 }));
  await assert.rejects(
    verifyTelegramInitData(tampered.toString(), BOT_TOKEN, 3600, NOW),
    /signature is invalid/
  );
});

test("rejects duplicate initData fields", async () => {
  const initData = makeInitData({
    auth_date: String(NOW - 30),
    query_id: "query-test",
    user: JSON.stringify({ id: 987654321 })
  });
  await assert.rejects(
    verifyTelegramInitData(`${initData}&user=%7B%22id%22%3A1%7D`, BOT_TOKEN, 3600, NOW),
    /Duplicate Telegram init data field/
  );
});

test("rejects expired initData", async () => {
  const expired = makeInitData({
    auth_date: String(NOW - 7200),
    query_id: "query-old",
    user: JSON.stringify({ id: 987654321 })
  });
  await assert.rejects(
    verifyTelegramInitData(expired, BOT_TOKEN, 3600, NOW),
    /expired/
  );
});

test("the server catalog contains only positive XTR prices and fixed grants", () => {
  assert.deepEqual(Object.keys(PRODUCTS), [
    "coins_150",
    "coins_400",
    "coins_950",
    "coins_1200",
    "coins_3600"
  ]);
  for (const product of Object.values(PRODUCTS)) {
    assert.ok(Number.isSafeInteger(product.priceStars));
    assert.ok(product.priceStars > 0);
    assert.equal(product.grant.type, "coins");
  }
});

function makeInitData(fields) {
  const entries = Object.entries(fields).sort(([left], [right]) =>
    left < right ? -1 : left > right ? 1 : 0
  );
  const dataCheckString = entries.map(([key, value]) => `${key}=${value}`).join("\n");
  // Independent reference signing: secret_key = HMAC_SHA256(key="WebAppData", message=bot_token).
  const secretKey = createHmac("sha256", "WebAppData").update(BOT_TOKEN).digest();
  const hash = createHmac("sha256", secretKey).update(dataCheckString).digest("hex");
  const params = new URLSearchParams(entries);
  params.set("hash", hash);
  return params.toString();
}
