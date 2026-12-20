# Публикация Puzzle Match Kit в Telegram (Mini App)

Игра на Unity 6 собирается в WebGL и открывается в Telegram как **мини-приложение (Mini App)**.
Проект уже подготовлен: добавлены Telegram-шаблон загрузочной страницы и скрипт сборки.

## Что добавлено в проект

| Файл | Назначение |
|---|---|
| `Assets/WebGLTemplates/Telegram/index.html` | Загрузочная страница: подключает `telegram-web-app.js`, разворачивает окно на весь экран (`ready`, `expand`, `requestFullscreen`), учитывает безопасные зоны (вырезы экрана, шапка Telegram), блокирует вертикальные свайпы-закрытия, показывает экран «Поверните устройство» в ландшафте, экран загрузки с прогрессом и экран ошибки с кнопкой «Повторить». В обычном браузере тоже работает. |
| `Assets/PuzzleMatchKit/Scripts/GameVanilla/Editor/TelegramWebGLBuilder.cs` | Сборка WebGL: пункт меню **Tools → Puzzle Match Kit → Build WebGL for Telegram** и метод для командной строки `GameVanilla.Editor.TelegramWebGLBuilder.BuildFromCommandLine`. |

Скрипт сборки сам выставляет настройки: шаблон `PROJECT:Telegram`, сжатие **Gzip + Decompression Fallback**
(сборка работает на любом статическом хостинге, даже если тот не отдаёт `Content-Encoding` для `.gz`),
без Threads (Telegram WebView не даёт COOP/COEP-заголовки), без хешей в именах файлов.

## 1. Сборка

**Из Unity:** откройте проект, дождитесь импорта и выберите
**Tools → Puzzle Match Kit → Build WebGL for Telegram**.
Готовая сборка появится в папке `Build/WebGL/` (откроется в проводнике).

**Из командной строки (без открытого редактора):**

```powershell
& "E:\soft\Unity\6000.0.85f2\Editor\Unity.exe" -batchmode -quit `
  -projectPath "E:\unity games vs code copilot\Puzzle Match Kit\puzzle Match Kit" `
  -buildTarget WebGL `
  -executeMethod GameVanilla.Editor.TelegramWebGLBuilder.BuildFromCommandLine `
  -logFile "Build\webgl-build.log"
```

Код возврата `0` — успех, `1` — ошибка (подробности в `Build\webgl-build.log`, строки с `[TelegramWebGL]`).

## 2. Проверка локально

```powershell
cd "E:\unity games vs code copilot\Puzzle Match Kit\puzzle Match Kit\Build\WebGL"
python -m http.server 8080
```

Откройте `http://localhost:8080` в браузере (Chrome/Edge). Открывайте DevTools → Console:
ошибок быть не должно. В обычном браузере Telegram-вызовы не выполняются (платформа `unknown`),
поэтому консоль остаётся чистой.

## 3. Хостинг (нужен HTTPS)

Telegram открывает Mini App только по `https://`-адресу. Папка для загрузки — **всё содержимое `Build/WebGL/`**
(`index.html`, `Build/`, `StreamingAssets/` и т.д.). Подходит любой статический хостинг:

- **Cloudflare Pages** — бесплатно, CDN, свой домен. Через дашборд: *Workers & Pages → Create → Pages → Upload assets*,
  перетащить папку `Build/WebGL`, получить адрес `https://<имя>.pages.dev`.
  Либо из консоли: `npx wrangler pages deploy "Build/WebGL" --project-name puzzle-match`.
- **Netlify Drop** — перетащить папку `Build/WebGL` на https://app.netlify.com/drop, сразу получить HTTPS-ссылку.
- **GitHub Pages** — положить содержимое `Build/WebGL` в ветку `main` (или `gh-pages`) публичного репозитория,
  включить Pages в настройках репозитория (Source: Deploy from a branch).
- **Свой сервер / VPS** — nginx/apache с HTTPS-сертификатом (Let's Encrypt), корень сайта = `Build/WebGL`.

## 4. Бот и Mini App в @BotFather

1. Откройте [@BotFather](https://t.me/BotFather) → `/newbot` → имя и username бота (username должен заканчиваться на `bot`).
   Сохраните токен (никому не показывайте).
2. `/newapp` → выберите бота → название игры → описание → загрузите иконку 640×360 →
   укажите URL хостинга из шага 3 (например, `https://puzzle-match.pages.dev`).
   Получите прямую ссылку вида `https://t.me/<bot>/<app>`.
3. В `/mybots` → выберите бота → **Bot Settings → Menu Button** → укажите текст кнопки (например, «Играть»)
   и тот же URL — кнопка запуска появится в чате с ботом.
4. Для игры в портретной ориентации и на весь экран: `/mybots` → бот → **Bot Settings → Configure Mini App**:
   включите полноэкранный режим (Full Screen), при желании — портретную ориентацию и иконку/цвета экрана загрузки.

Готово: ссылка `https://t.me/<bot>/<app>` открывает игру прямо в Telegram (мобильный и десктоп).

## 5. Что важно знать о текущей версии

- **Покупки в магазине.** Плагин Unity IAP в проекте не подключён (символ `UNITY_IAP` не задан),
  поэтому в WebGL кнопки покупки монет просто начисляют монеты бесплатно (так было и в исходном проекте).
  Реальные платежи в Telegram — это Telegram Stars / платежи через бота и backend (нужен сервер).
- **Реклама.** Unity Ads отключён (нет `UNITY_ADS`), кнопки рекламы работают без показа.
- **Сохранения.** Прогресс хранится в `PlayerPrefs` → IndexedDB браузера Telegram. Он привязан к домену:
  при смене адреса хостинга прогресс пользователей не переносится. Для синхронизации между устройствами
  понадобится облачное сохранение (например, `Telegram.WebApp.CloudStorage` + `initData` для авторизации).
- **Обновление игры.** Пересоберите (`Tools → Puzzle Match Kit → Build WebGL for Telegram`) и заново загрузите
  содержимое `Build/WebGL` на хостинг. Адрес Mini App в BotFather менять не нужно.

## 6. Результат проверки сборки (19.12.2026)

- Сборка `Build/WebGL`: **успешно, 0 ошибок**, 1 предупреждение компилятора (устаревший
  `FindObjectOfType` в `SoundManager.cs` — безвредно), объём ~44 МБ (`.data.unityweb` 33,6 МБ + `.wasm.unityweb` 10,4 МБ).
- Исправлена ошибка времени выполнения `UnityException: Transform child out of bounds`:
  `HomeScene.UpdateButtons()` и `InGameSettingsPopup.UpdateButtons()` обращались к `GetChild(1)`,
  хотя у кнопок звука/музыки на главном экране один дочерний объект. Теперь состояние кнопок на главном экране
  показывается приглушением иконки (родные иконки `icon_sound.png` / `icon_music.png`), а в игровом попапе
  настроек `SpriteSwapper` ищется через `GetComponentInChildren` вместо жёсткого индекса.
- Проверено в Chromium: загрузка без ошибок в консоли, главный экран, карта уровней, старт уровня и игровой процесс,
  сохранение прогресса (PlayerPrefs → IndexedDB) работает. Единственное предупреждение в консоли —
  `WebGL: INVALID_ENUM: getInternalformatParameter` (внутреннее сообщение Unity/ANGLE, на игру не влияет).

