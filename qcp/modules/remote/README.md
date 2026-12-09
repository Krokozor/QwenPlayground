# remote — QCP-модуль удалённого контроля машины

Модуль, который **запускается на удалённой машине** и даёт агенту контроль над ней:
shell-команды, файловые операции, управление десктопом (скриншот/мышь/клавиатура),
интерактивная консоль. Идея — «ты сам мог пользоваться ресурсами соседнего компа»
(например, эмулятором мобильных, который не запускается локально).

**Статус: R6b** — работает TCP-транспорт, тул `shell`, файловые тулы
(`read_file`/`write_file`/`list_dir`/`grep`/`glob`), **десктоп-тулы** (скриншот/мышь/клавиатура/
окна + виртуальный курсор), **консоль (ConPTY)** (`pty_start`/`pty_send`/`pty_read`/`pty_stop`/
`pty_list`), аудит-лог действий, **WebUI-пульт** (`--webui`: live-превью экрана + статус +
аудит-лог), **модель безопасности с ручным гейтом** (R6a: сервер стартует только по команде
владельца из WebUI, опциональный токен в auth-кадре хендшейка) и **доступ через интернет**
(R6b: WebSocket-транспорт + Cloudflare quick tunnel — модуль сам поднимает туннель и показывает
публичный `wss://` URL в WebUI).

## Почему не stdio, а TCP

Обычные QCP-модули (demo, sandbox3d) говорит по **stdio** — харнесс запускает процесс.
Этот модуль живёт на **другой машине**, поэтому харнесс не может его запустить — он
**подключается как TCP-клиент** (`QcpServerConfig.Url = tcp://host:port`). Протокол QCP
транспорт-агностичен (кадры на `Stream`), поэтому framing/handshake/events не отличаются
от stdio-модулей — меняется только канал.

## Структура

```
remote/
├── README.md                  ← этот файл
├── test_qcp_client.py         ← минимальный standalone QCP-клиент для тестов (TCP)
├── tests/
│   └── Remote.Module.Tests/   ← xunit-тесты (протокол, glob, CSRF/Host-гарды, лимиты, wheel-чанки, UTF-8)
└── src/Remote.Module/
    ├── Remote.Module.csproj   ← Exe, net10.0, AssemblyName=remote
    ├── Program.cs             ← entry point: аргументы, WebUI-пульт, гейт, keep-alive
    ├── GateService.cs         ← гейт QCP-сервера: ручная активация/остановка, трекинг подключений (R6a)
    ├── TunnelService.cs       ← Cloudflare quick tunnel: subprocess cloudflared + парсинг URL (R6b)
    ├── ModuleConfig.cs        ← персист токена (%LOCALAPPDATA%\RemoteQcp\config.json), R6a
    ├── Limits.cs              ← ВСЕ внутренние лимиты/дефолты модуля в одном месте (важные числа)
    ├── RemoteModule.cs        ← capabilities + auth-хендшейк + диспетчер + хендлеры тулов
    ├── FileOps.cs             ← файловые операции (read/write/list/grep/glob) + GlobMatcher
    ├── DesktopControl.cs      ← Win32 десктоп (скриншот/мышь/клавиатура/окна) + виртуальный курсор
    ├── PtyProcess.cs          ← ConPTY (псевдоконсоль), порт из харнесса
    ├── PtySessions.cs         ← менеджер PTY-сессий (словарь + курсор ReadOffset)
    ├── AuditLog.cs            ← аудит-лог вызовов тулов и событий гейта (%LOCALAPPDATA%\RemoteQcp\audit.log)
    ├── WebUi.cs               ← HttpListener-пульт (live-превью + статус + аудит + управление гейтом), R5/R6a
    ├── webui.html             ← страница пульта (embedded resource)
    ├── assets/
    │   └── QwenCursor_96.png  ← курсор, рисуемый на скриншотах (embedded resource)
    └── Protocol/
        ├── QcpStreamIO.cs     ← framing ([4-byte len][kind][payload]), адаптировано из sandbox3d
        ├── WsStream.cs        ← адаптер WebSocket→Stream (кадры QCP поверх WS), R6b
        └── QcpEnvelope.cs     ← JSON envelope, адаптировано из sandbox3d
```

**Протокольные константы** (кап кадра, kinds, mime-теги, таймауты хендшейка) живут НЕ в модуле,
а в `qcp/shared/QcpProtocolLimits.cs` — ОДИН файл, компилируемый и в харнесс, и в модуль:
значения на обеих сторонах wire физически не могут разъехаться (кап кадра — 64 МБ на обеих
сторонах; история расхождения 128 vs 64 МБ — багхант-итерация 2, H1). Внутренние лимиты
модуля (капы тулов, дефолты) — в `Limits.cs`. Все значения запинены тестами
(`Remote.Module.Tests/ProtocolLimitsTests.cs` + `QwenPlayground.Core.Tests/QcpProtocolLimitsTests.cs`).

## Сборка

```
dotnet build src/Remote.Module/Remote.Module.csproj
dotnet test tests/Remote.Module.Tests/Remote.Module.Tests.csproj
```

Для деплоя на удалённую машину без установки .NET — self-contained single-file:

```
dotnet publish src/Remote.Module/Remote.Module.csproj -c Release -r win-x64 -p:SelfContained=true -p:PublishSingleFile=true
```

(один `.exe`, ~60–100 МБ, .NET ставить не надо).

## Запуск

```
dotnet src/Remote.Module/bin/Debug/net10.0/remote.dll --port 8766 --webui 8767
```

Аргументы:
- `--port <port>` — TCP-порт QCP (дефолт 8766; 0 → ОС назначит свободный — реальный порт
  виден в WebUI «Статус» и в `GET /api/status`/`GET /api/gate` как `actualPort`).
- `--host <host>` — адрес бинда (дефолт `127.0.0.1` = только localhost).
- `--webui <port>` — HTTP-порт пульта владельца. **Пульт поднимается всегда** — через него
  владелец активирует сервер и смотрит подключения. Без `--webui` сервер можно активировать
  только через `--autostart`.
- `--autostart [on|off]` — стартовать ли QCP-сервер автоматически при запуске. **По умолчанию
  off** — сервер включается вручную из WebUI (модель безопасности R6a). Флаг — для dev-режима,
  чтобы не дёргать терминал при частых перезапусках.
- `--token <секрет>` — «предвыбранный» токен гейта: поле в WebUI будет заполнено им, но
  активация всё равно ручная. Без токена — свободный вход (любой коннект принимается и
  логируется). Токен можно также ввести и сохранить прямо в WebUI (`ModuleConfig`).
- `--wsport <port>` — WebSocket-порт QCP (дефолт 8768; 0 = без WS). Бинд только `127.0.0.1` —
  для Cloudflare-туннеля (R6b). Поднимается вместе с гейтом.
- `--tunnel` — включить Cloudflare quick tunnel (модуль сам поднимает cloudflared и показывает
  публичный `wss://` URL в WebUI). Требуется `--cloudflared`.
- `--cloudflared <путь>` — путь к `cloudflared.exe` (для `--tunnel`).

**Поведение по умолчанию (R6a):** модуль стартует, поднимает WebUI-пульт, но QCP-порт
**закрыт**, пока владелец вручную не нажмёт «Активировать» в WebUI. В stderr печатается
`QCP server OFF — activate it manually in the WebUI`. С `--autostart on` — сразу
`TCP-LISTENING <port>`.

## Подключение из харнесса

Запись в `QcpModules` (через `set_setting`, PascalCase):

```json
{ "Name": "remote", "Enabled": true, "Command": "", "Args": [], "Env": {},
  "Url": "tcp://127.0.0.1:8766", "Description": "Remote machine control", "Token": "<секрет>" }
```

Поле `Token` (опционально) — если гейт модуля активирован с токеном, харнесс пошлёт его
auth-кадром при хендшейке (QCP.md §5.2). Без токена в конфиге — свободный вход.

Затем `qcp_reload` → модуль появится как `remote` с тулами `remote_shell` и т.д.
Имя модуля на wire — `remote` (без `_`; namespaced-тулы парсятся по первому подчёркиванию).

## Тест без харнесса

`test_qcp_client.py` — минимальный QCP-клиент (читает capabilities, зовёт тул, печатает
ответ). Полезен, когда тул ещё не в списке функций агента, или для отладки протокола:

```
python test_qcp_client.py --port 8766 --tool shell --args "{\"command\":\"echo hello\"}"
python test_qcp_client.py --port 8766 --token <секрет>   # если гейт требует токен
```

`--token` — отправить auth-кадр до capabilities (иначе при включённом токене будет отказ
`connection rejected`).

## Тул `shell`

Выполняет команду на удалённой машине (`cmd.exe` на Windows, `/bin/sh` на Unix),
возвращает `exit_code` + stdout + stderr. Параметры: `command` (обязательный),
`cwd` (рабочая директория, опц.), `timeout` (секунды, дефолт 120, кап 3600).
Вывод каждой из потоков ограничен 10 МБ (остальное дренается, чтобы процесс не
блокировался, и в ответе помечается «truncated»).

## Файловые тулы (R2)

Нативно в C# (System.IO), пути — относительно рабочей директории модуля или абсолютные:

- **`read_file`** — прочитать текстовый файл (`path`, `max_bytes` дефолт 1MB). Бинарные
  файлы репортятся, а не показываются.
- **`write_file`** — записать файл (`path`, `content`, `append`). Родительские директории
  создаются автоматически.
- **`list_dir`** — список директории (`path`): поддиректории + файлы с размерами.
- **`grep`** — поиск по regex (`pattern`, `path`, `glob`-фильтр, `ignore_case`,
  `max_results` дефолт 100). Пропускает бинарные файлы. Возвращает `path:line: content`.
- **`glob`** — поиск файлов по glob-паттерну (`pattern`, `base_path`). Поддерживает
  `*`, `**`, `?`.

**Семантика glob** (как в ripgrep/git): паттерн **без** разделителей (напр. `*.cs`)
матчится по **имени файла** на любой глубине; паттерн **с** разделителями (напр. `src/*.cs`,
`**/*.cs`) — по полному относительному пути. Поэтому `grep --glob *.cs` находит .cs-файлы
в поддиректориях, как и ожидает агент.

## Десктоп-тулы (R3)

Реимплементация Desktop-полки харнесса (`DesktopControl.cs`, Win32 P/Invoke). **Windows-only**
(гейтнуты `OperatingSystem.IsWindows()`; на других OS тулы вежливо отказывают). Координаты
скриншота == координаты ввода (pixel-perfect: читаешь позицию с картинки — отдаёшь её обратно).

- **`screenshot`** — захват всего виртуального экрана (все мониторы) → PNG **бинарь-кадром**
  (mime 1). На скриншот рисуется **виртуальный Qwen-курсор** в позиции мыши (embedded
  `QwenCursor_96.png`, хотспот 34,15) — видно, куда наведён/нажат курсор; фолбэк — прицел.
- **Мышь:** `move` (x,y), `click` (x,y,button,clicks 1–3), `scroll` (x,y,delta), `drag`
  (x1,y1,x2,y2,button), `cursor_pos` (текущая позиция).
- **Клавиатура:** `type` (текст, Unicode/layout-independent), `key` (одна клавиша или
  комбинация с модификаторами ctrl/shift/alt/win).
- **Окна:** `list_windows` (видимые окна: заголовок/класс/границы/активное), `focus_window`
  (по части заголовка), `info_at_point` (что под точкой x,y).
- **`whoami`** — host/OS/user/разрешение/рабочая директория. Якорь «тут/там»: убедись, что
  управляешь нужной машиной. Работает и не-Windows (кроме строки экрана).

## Консоль-тулы (R4)

Реимплементация Console-полки харнесса (ConPTY — псевдоконсоль с «настоящим терминалом»:
ReadConsole, «нажмите любую клавишу», stdin, экранная отрисовка). **Windows-only.**

- **`pty_start`** — запустить команду на псевдоконсоли (`command`, опц. `cwd`). Обёрнута в
  `cmd /c chcp 65001` для UTF-8. Детект мгновенного краша (опечатка в команде → сразу log tail).
  Возвращает pid.
- **`pty_send`** — напечатать в терминал сессии (`pid`, `text` и/или `key`, `enter`). Спец-
  клавиши: enter/tab/escape/backspace/ctrl_c/ctrl_d/стрелки/home/end/delete/insert/f1-f12.
  `enter` (авто-Enter после текста) по умолчанию true только когда задан `text`; key-only
  посылки (например `ctrl_c`) без Enter не добавляются.
- **`pty_read`** — прочитать **НОВЫЙ** вывод с последнего чтения (per-session курсор) —
  REPL-цикл саморазградивается: send → read → send → read. `(no new output)`, если ничего нового.
  Не режет UTF-8 по середине символа (незавершённая последовательность подождёт следующий read).
  Вся история — в лог-файле (читается через `read_file`).
- **`pty_stop`** — закрыть сессию: убивает дерево процессов (`Kill(entireProcessTree)`) и
  закрывает псевдоконсоль.
- **`pty_list`** — список сессий (pid, состояние running/exited, возраст, команда, путь к логу);
  вышедшие сессии подчищаются автоматически.

Логи сессий — в `%LOCALAPPDATA%\RemoteQcp\pty_<guid>.log`.

## Аудит-лог

Каждый вызов тула (время/тул/аргументы), ошибки и события гейта пишутся в
`%LOCALAPPDATA%\RemoteQcp\audit.log` (`AuditLog.cs`). Best-effort — логирование никогда не
роняет сам вызов. База под WebUI: «remote должен логировать твои действия».

## WebUI-пульт (R5 + гейт R6a)

Отдельный HTTP-порт (`--webui <port>`) — `WebUi.cs` (HttpListener) + `webui.html` (embedded).
Это **локальный пульт владельца** (бинд только `127.0.0.1`/`localhost`, открыт — что в системе
юзера, вопрос юзера). Single-page с **вкладками** (каждая панель на всю ширину):

- **🎛 Управление** — гейт QCP-сервера (R6a): большая кнопка **▶ Активировать / ⏹ Выключить**,
  поле токена (+💾 «запомнить» — сохраняется на стороне модуля, `ModuleConfig`), список
  **активных подключений** (peer/возраст/чат) и **лог событий гейта** (activate/deactivate/
  connect/disconnect/rejected). Здесь владелец видит, кто и когда стучится, и может в любой
  момент выключить сервер (сменить ключ / включить без ключа).
  (`GET /api/gate`, `POST /api/activate`, `POST /api/deactivate`.)
  Плюс карточка **🌐 Cloudflare-туннель** (R6b): публичный `wss://` URL + кнопка «копировать»
  (копирует wss://-вариант для харнесса) + кнопки Туннель/Стоп. (`GET /api/tunnel`,
  `POST /api/tunnel/start`, `POST /api/tunnel/stop`.)
- **🖥 Экран** — live-превью: большой `<img>`, автообновление ~2с (`GET /api/screenshot` → PNG
  виртуального экрана; Windows-only, иначе 501). Видно, что делает агент на удалённой машине.
- **ℹ️ Статус** — host/OS/user/uptime/pid/порты/число PTY-сессий/путь к аудиту
  (`GET /api/status` → JSON).
- **📝 Аудит** — таблица последних вызовов (`GET /api/audit?limit=N` → JSON, парсит хвост
  audit.log).

В шапке — чип состояния гейта (⛔ выключен / ✅ свободный вход / 🔒 токен + счётчик подключений).
Автообновление тикает для активной вкладки + чип гейта — всегда.

### Модель безопасности (R6a)

Решение владельца: **сервер не активен, пока владелец вручную не включит его** в WebUI.
- По умолчанию (без `--autostart`) QCP-порт закрыт — коннекты отклоняются.
- Активация: **свободный вход** (пустой токен — любой коннект принимается и логируется) или
  **с токеном** (коннекты только с верным токеном).
- Токен хранится **на стороне модуля** (`%LOCALAPPDATA%\RemoteQcp\config.json`), не в браузере.
- Ручное выключение закрывает листенер **и все активные соединения** (можно сразу сменить ключ).
- Токен ездит в **auth-кадре** хендшейка (QCP.md §5.2): харнесс (`QcpServerConfig.Token`) →
  модуль сверяет до отправки capabilities. Не совпал → `error`-кадр и разрыв.
- Скриншот-эндпоинт показывает экран, поэтому через туннель (R6b) без токена выставлять нельзя.
- **CSRF-гард** на state-changing POST'ах (`/api/activate`, `/api/deactivate`,
  `/api/tunnel/start|stop`): чужой Origin отклоняется (403), тело — только `application/json`
  (form-POST из чужой страницы не пройдёт), битый JSON → 400 (а не тихий свободный вход).
- **Host-гард** (DNS-rebinding, багхант-итерация 2 H3): на ВСЕ запросы пульта принимается
  только `Host: 127.0.0.1:<порт>` / `localhost:<порт>` / `[::1]:<порт>` — чужой Host (например
  `evil.com`, отребинженный на 127.0.0.1) получает 403. Без этого злая страница владельца могла
  читать GET-эндпоинты same-origin: токен гейта (`/api/gate`), скриншоты, аудит.

Запуск с WebUI:
```
dotnet ...remote.dll --port 8766 --webui 8767                      # ручной гейт (дефолт)
dotnet ...remote.dll --port 8766 --webui 8767 --autostart on       # dev: сервер сразу
dotnet ...remote.dll --port 8766 --webui 8767 --autostart on --token …  # dev + токен
# → http://127.0.0.1:8767/
```

## Cloudflare-туннель (R6b)

Чтобы достучаться до модуля **через интернет** (когда он на действительно другой машине за NAT),
модуль сам поднимает Cloudflare quick tunnel — «удалённая машина анонсирует своё присутствие»:

1. `--tunnel --cloudflared <путь>` — модуль запускает `cloudflared tunnel --url http://localhost:<wsport>`
   (subprocess), ждёт публичный URL из его stderr и показывает его в WebUI (карточка «🌐
   Cloudflare-туннель»; кнопка «копировать» отдаёт `wss://`-вариант для харнесса).
2. Туннель прокидывает публичный `wss://<random>.trycloudflare.com` на локальный **WS-порт**
   модуля (`--wsport`, дефолт 8768). Сырой TCP туннель не прокидывает — поэтому WS-транспорт
   (кадры QCP бинарными WS-сообщениями, адаптер `WsStream`).
3. Владелец копирует URL и даёт его харнессу (`QcpServerConfig.Url = wss://<random>...`). Харнесс
   коннектится через интернет → Cloudflare edge (TLS) → cloudflared (QUIC) → localhost:8768 → модуль.
4. Токен-гейт (R6a) работает и через туннель: auth-кадр хендшейка проверяется как обычно.

URL **эфемерный**: живёт пока работает cloudflared, меняется при каждом перезапуске. Случайный
адрес — дополнительная (не единственная!) защита; для реального использования **включай токен**
(`--token` или через WebUI), иначе любой, кто узнает URL, получит контроль над машиной. Туннель
независим от гейта: URL стабилен при deactivate/activate гейта (менится только при рестарте
cloudflared). Кнопки Туннель/Стоп в WebUI — ручное управление без перезапуска модуля.

## Роадмап

- **R1 (готово):** TCP-транспорт + тул `shell`.
- **R2 (готово):** файловые тулы (`read_file`/`write_file`/`list_dir`/`grep`/`glob`) — нативно в C#.
- **R3 (готово):** десктоп (`screenshot` бинарь-кадром + виртуальный курсор, `move`/`click`/
  `scroll`/`drag`/`type`/`key`/`cursor_pos`, окна, `whoami`) — Win32.
- **R4 (готово):** интерактивная консоль (ConPTY: `pty_start`/`pty_send`/`pty_read`/`pty_stop`/`pty_list`).
- **R5 (готово):** WebUI-дашборд (`--webui`: live-превью экрана + статус + аудит-лог).
- **R6a (готово):** ручная активация сервера + токен в auth-кадре хендшейка + панель
  «Управление» в WebUI (подключения, лог событий, токен на стороне модуля).
- **R6b (готово):** WebSocket-транспорт + Cloudflare quick tunnel (`--tunnel --cloudflared`):
  модуль сам поднимает туннель и показывает публичный `wss://` URL в WebUI; доступ через интернет
  (TLS на edge + токен-гейт R6a).

## Лимиты и дефолты

Все «важные числа» модуля — в `src/Remote.Module/Limits.cs` (внутренние) и
`qcp/shared/QcpProtocolLimits.cs` (протокольные, общие с харнессом). Значения запинены тестами.

| что | значение | где |
|---|---|---|
| Кап кадра QCP (обе стороны) | 64 МБ | `QcpProtocolLimits.MaxFramePayloadBytes` |
| Кап transferring файла (get_file/put_file) | 40 МБ | `Limits.MaxTransferBytes` |
| shell: дефолтный таймаут / кап | 120 с / 3600 с | `Limits.ShellDefaultTimeoutSec` / `ShellMaxTimeoutSec` |
| shell: кап stdout/stderr | 10 МБ на поток | `Limits.ShellMaxOutputBytes` |
| shell: дренуаж после выхода (H1) | 5 с | `Limits.ShellDrainTimeoutSec` |
| read_file: дефолт / кап параметра / капробник | 1 МБ / 16 МБ / 8 КБ | `Limits.ReadDefaultMaxBytes` / `ReadMaxAllowedBytes` / `ReadBinaryProbeBytes` |
| grep: дефолт / кап параметра результатов | 100 / 1000 | `Limits.GrepDefaultMaxResults` / `GrepMaxResultsAllowed` |
| grep: regex-таймаут (на match) / суммарный бюджет | 5 с / 30 с | `Limits.GrepMatchTimeoutSec` / `GrepTotalTimeoutSec` |
| grep: капробник / кап строки | 1 КБ / 1 МБ симв. | `Limits.GrepBinaryProbeBytes` / `GrepMaxLineChars` |
| glob: regex-таймаут (H2) | 5 с | `Limits.GlobMatchTimeoutSec` |
| list_dir / glob: кап записей | 500 | `Limits.ListMaxEntries` / `GlobMaxResults` |
| pty_read: дефолт / минимум / кап параметра | 65536 / 256 / 4 МБ | `Limits.PtyReadDefaultBytes` / `PtyReadMinBytes` / `PtyReadMaxBytes` |
| pty: retention логов (M2) | 7 дней | `Limits.PtyLogRetentionDays` |
| pty_start: детект мгновенного краша | 1.5 с | `Limits.PtyCrashDetectMs` |
| auth-таймаут хендшейка (модуль) | 10 с | `QcpProtocolLimits.ModuleAuthTimeoutSeconds` |
| таймаут хендшейка (харнесс) | 15 с | `QcpProtocolLimits.HarnessHandshakeTimeoutSeconds` |
| ожидание BIN-кадров (харнесс) | 10 с | `QcpProtocolLimits.HarnessBinaryWaitTimeoutSeconds` |
| /api/audit: дефолт / кап limit | 40 / 200 | `Limits.AuditDefaultLimit` / `AuditMaxLimit` |
| хвост audit.log для WebUI | 256 КБ | `Limits.AuditTailBytes` |
| ring событий гейта (WebUI) | 100 | `Limits.GateEventRingSize` |
| макс. одновременных подключений (L9) | 16 | `Limits.MaxConnections` |
| screenshot: кап пикселей вирт. экрана (L5) | 100 Мпикс | `Limits.MaxScreenshotPixels` |
| колесо: юнитов на щелчок / кап на событие | 120 / 1200 | `Limits.WheelNotchUnits` / `WheelMaxPerEvent` |

Инварианты, которые пиннит тест: auth-таймаут модуля < таймаута хендшейка харнесса (auth-error
кадр успевает прийти); 40 МБ + overhead < капа кадра (кадры get_file/put_file всегда проходят).

## Безопасность

Модуль биндится только на `127.0.0.1`. С R6a сервер **не активен, пока владелец вручную не
включит его** в WebUI, и может потребовать **токен** (auth-кадр хендшейка, QCP.md §5.2; токен
хранится на стороне модуля). Все коннекты/отказы логируются (панель «Управление» + audit.log).
Перед выходом за localhost нужен CF-туннель (R6b, TLS на edge) — модуль поднимает его сам
(`--tunnel`). Токен по «голому» TCP в интернет без туннеля не годится (открытый текст). Помни:
эфемерный случайный URL — это obscurity, а не защита; **включай токен** для реального доступа.

**WS Origin-гард (багхант-итерация 3, H3).** WS-порт (через который работает CF-туннель)
проверяет `Origin` WS-handshake: не-браузерные клиенты (харнесс, cloudflared, CLI) Origin не
шлют и проходят; **браузер** Origin шлёт всегда — и браузеры считают `127.0.0.1` trusted-origin
(mixed-content-блок на `ws://localhost` не действует). Без этого гарда ЛЮБАЯ webpage, открытая
в браузере владельца, могла бы подключиться к `ws://127.0.0.1:<wsport>` и — в режиме свободного
входа — получить полный QCP-канал (shell/десктоп). Чужой Origin → 403 + событие в логе гейта.

**Кап подключений (итерация 3, L9).** Не более `Limits.MaxConnections` (16) одновременных
коннектов (TCP+WS); превышение → отказ + событие в логе. Харнесс держит 1–2, так что легитимное
использование не затрагивается — кап страхует от resource exhaustion (напр. через туннель в
режиме свободного входа, где неаутентифицированные коннекты держат ресурсы до 10 с auth-таймаута).

## Кросс-OS

Ядро (протокол, `shell`, файловые тулы) кросс-платформенно (.NET). Десктоп и
ConPTY — Windows-специфичны (Win32/ConPTY); для Linux/macOS нужны платформенные
реализации (`IDesktopControl`/`IConsoleControl`) — позже.