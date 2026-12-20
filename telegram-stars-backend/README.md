# Puzzle Match Kit — Telegram Stars backend

Отдельный Cloudflare Worker для Telegram Stars и Cloudflare D1. Unity-проект не подключён и не изменён. Worker проверяет Telegram Mini App `initData`, сам выбирает цену из серверного каталога, создаёт Telegram invoice в `XTR`, обрабатывает pre-checkout и successful payment, а также отдаёт оплаченные, но ещё не подтверждённые покупки для восстановления.

## Каталог

Цены ниже — **временные тестовые значения в Stars**, а не рекомендации по цене. Товар и сумма гранта заданы только в `src/index.js`; клиент передаёт лишь `productId`.

| `productId` | Тестовая цена | Грант |
|---|---:|---:|
| `coins_150` | 1 XTR | 150 монет |
| `coins_400` | 2 XTR | 400 монет |
| `coins_950` | 3 XTR | 950 монет |
| `coins_1200` | 5 XTR | 1200 монет |
| `coins_3600` | 8 XTR | 3600 монет |

`provider_token` передаётся Telegram Bot API как пустая строка, как требуется для Stars (`currency: "XTR"`).

## Требования

- Node.js 20 или новее и npm.
- Cloudflare account с доступом к Workers и D1; для локальной разработки аккаунт не нужен.
- Telegram bot для end-to-end проверки. Не помещайте токен в файлы проекта.
- Бесплатного плана достаточно для разработки и небольших нагрузок в пределах действующих лимитов Cloudflare; проверьте актуальные квоты перед развёртыванием.

## Локальный запуск

1. Перейдите в `telegram-stars-backend`, установите зависимости и проверьте unit-тесты:

   ```sh
   npm install
   npm test
   ```

2. Примените схему к локальной D1-базе Wrangler:

   ```sh
   npm run db:local
   ```

   Для локального запуска не создаётся удалённая D1 и не требуется Cloudflare account. В `wrangler.toml` указан фиктивный UUID; не используйте его для удалённой базы.

3. Создайте `telegram-stars-backend/.dev.vars` (файл игнорируется Git) с локальными значениями:

   ```dotenv
   BOT_TOKEN=токен_тестового_бота
   WEBHOOK_SECRET=длинная_случайная_строка_из_A-Z_a-z_0-9_-
   ENABLE_INVOICES=true
   ALLOWED_ORIGINS=http://localhost:8787
   ```

   Для локальной проверки без создания настоящих счетов оставьте `ENABLE_INVOICES=false`. Для реального вызова Bot API используйте тестового бота и учитывайте, что созданный счёт может привести к реальному списанию Stars в зависимости от среды Telegram.

4. Запустите Worker:

   ```sh
   npm run dev
   ```

   Локальный URL по умолчанию: `http://localhost:8787`. Unit-тесты не требуют токена и не вызывают Telegram API.

## Развёртывание Cloudflare

1. Создайте D1 и укажите выданный ID в `wrangler.toml`:

   ```sh
   npx wrangler d1 create puzzle-match-stars
   ```

   Замените фиктивный UUID `00000000-0000-0000-0000-000000000000` на выданный `database_id`.

2. Установите схему в удалённую D1:

   ```sh
   npm run db:remote
   ```

3. Задайте секреты через Wrangler. Значения вводятся интерактивно и не добавляются в исходники:

   ```sh
   npx wrangler secret put BOT_TOKEN
   npx wrangler secret put WEBHOOK_SECRET
   ```

   `WEBHOOK_SECRET` должен содержать только буквы, цифры, `_` или `-`; используйте случайное значение. Не передавайте секрет в аргументах команды и не сохраняйте его в репозитории.

4. Перед развёртыванием установите разрешённые origins и включите invoices в `wrangler.toml`:

   - замените `ALLOWED_ORIGINS` на точный origin хостинга Mini App;
   - измените `ENABLE_INVOICES` на `"true"` только когда готовы создавать счета.

   Не используйте `*` для CORS. Для локального адреса из шаблона разрешён только `http://localhost:8787`.

5. Разверните Worker только после проверки конфигурации:

   ```sh
   npm run deploy
   ```

6. Зарегистрируйте webhook через Telegram Bot API, подставив URL Worker и тот же `WEBHOOK_SECRET`, который установлен в Cloudflare. Пример для PowerShell:

   ```powershell
   $body = @{
     url = "https://ВАШ-WORKER.workers.dev/webhook"
     secret_token = $env:WEBHOOK_SECRET
     allowed_updates = @("pre_checkout_query", "message")
   } | ConvertTo-Json
   Invoke-RestMethod `
     -Method Post `
     -Uri "https://api.telegram.org/bot$($env:BOT_TOKEN)/setWebhook" `
     -ContentType "application/json" `
     -Body $body
   ```

   Задайте переменные в защищённом окружении терминала. Не вставляйте реальный токен в README, shell history или исходники. Проверить настройку можно `getWebhookInfo`.

## API

Все пользовательские endpoints требуют свежий Telegram `initData` в заголовке:

```http
Authorization: tma <initData>
```

Worker проверяет подпись HMAC по bot token, `auth_date` (по умолчанию не старше часа) и Telegram user ID. `initData` не принимается из полей JSON или query string.

### `POST /create-invoice`

Тело:

```json
{
  "productId": "coins_150",
  "idempotencyKey": "случайный-идентификатор-запроса"
}
```

`idempotencyKey` должен быть случайным значением длиной 16–80 символов. Если invoice URL уже сохранён, повтор с тем же ключом и товаром возвращает тот же заказ/счёт. Если попытка ещё выполняется или её итог неизвестен, endpoint возвращает `409` с `orderId` и не вызывает Telegram повторно. Повторное использование ключа для другого товара отклоняется. Цена и грант из тела запроса не принимаются.

Ответ:

```json
{
  "orderId": "uuid",
  "invoiceUrl": "https://t.me/..."
}
```

До вызова `createInvoiceLink` в D1 создаётся заказ. Worker передаёт `currency: "XTR"`, пустой `provider_token`, серверную цену и UUID заказа как invoice payload.

### `POST /webhook`

Единственный endpoint, который не использует `initData`. Запросы Telegram проверяются заголовком `X-Telegram-Bot-Api-Secret-Token` и секретом `WEBHOOK_SECRET`.

- `pre_checkout_query`: Worker сверяет payload, владельца заказа, статус, срок действия, currency и сумму со строкой заказа в D1, затем вызывает `answerPreCheckoutQuery`.
- `message.successful_payment`: платёж связывается с заказом только при совпадении пользователя, суммы и валюты. `telegram_payment_charge_id` уникален в D1. Повторный update не создаёт второе начисление; несопоставленные успешные платежи сохраняются со статусом `needs_review`, но не выдаются как покупка.
- Счёт создаётся один раз на idempotency key. Перед запросом к Telegram в D1 фиксируется попытка; при неопределённом исходе повторно вызвать `createInvoiceLink` для этого заказа нельзя, а `pre_checkout_query` отклоняется, пока invoice URL не сохранён. Это намеренный fail-closed режим: поскольку Bot API не предоставляет idempotency key для `createInvoiceLink`, автоматический retry после сетевого сбоя мог бы создать второй оплачиваемый invoice. Заказ со статусом создания `unknown` требует ручной проверки.
- Успешный payment update с повреждёнными обязательными полями записывается в `webhook_anomalies` по Telegram `update_id` и не теряется после подтверждения webhook. Сохранены только ограниченные платёжные поля, не исходный update.

### `GET /payment-status`

- `GET /payment-status?order_id=<uuid>` — статус принадлежащего пользователю заказа.
- `GET /payment-status` — список покупок со статусом `paid`, ещё не подтверждённых как полученные. В ответе есть сохранённый grant, поэтому уже оплаченная покупка восстанавливается после повторного запуска.

### `POST /acknowledge-delivery`

Дополнительный endpoint для завершения восстановления:

```json
{ "orderId": "uuid" }
```

Клиент должен применить grant **идемпотентно по `orderId`**, сохранить результат и только затем вызвать подтверждение. Это позволяет повторно получить неоплаченные подтверждением записи после сбоя.

Поскольку текущая игра хранит ресурсы в локальном `PlayerPrefs`, клиентское подтверждение не даёт строгой гарантии exactly-once при падении между локальным начислением и запросом подтверждения. Для строгой гарантии инвентарь следует сделать серверным либо обеспечить локальное начисление с журналом обработанных `orderId`. Сам Worker не подключает Unity и не меняет игровой проект.

## D1 и статусы

- `orders`: Telegram user ID, idempotency key, товар, снимок grant, цена в XTR, срок действия, invoice URL, статус и `invoice_state` (`not_started`, `creating`, `created`, `unknown`).
- `payments`: Telegram charge ID с `UNIQUE`, provider charge ID, пользователь, сумма/валюта и состояние `matched` или `needs_review`.
- `webhook_anomalies`: повреждённые successful-payment updates с уникальным Telegram `update_id` и ограниченными полями для ручного восстановления.
- Статусы заказа: `pending` → `paid` → `delivered`; `invoice_state` отдельно отражает жизненный цикл создания invoice.

Секреты не хранятся в D1. В `wrangler.toml` нет bot token; используйте Cloudflare Worker secrets. Не логируйте и не записывайте `initData`.
