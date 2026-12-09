# QCP — Qwen Context Protocol

> **Статус:** дизайн (Phase 4). Консолидировано 2026-11-26.
> **Дом:** протокол уровня харнесса (не Sandbox3D-специфичный). Sandbox3D — первый потребитель.
> **Старая спека:** [`../modules/sandbox3d/docs/specs/qcp.md`](../modules/sandbox3d/docs/specs/qcp.md)
> (заменена этим документом; там остался Sandbox3D-специфичный контекст).
> **Смежные:** [`../../docs/MCP.md`](../../docs/MCP.md) (Pigeon MCP — сторонние клиенты),
> [`../../docs/CONCEPTS.md`](../../docs/CONCEPTS.md).
> **API-док (как реализовать модуль):** [`QCP-MODULE.md`](QCP-MODULE.md) — developer guide
> (byte-layout, envelope, message types, minimal example). Этот документ — «почему»,
> QCP-MODULE.md — «как».

---

## 0. TL;DR

**QCP — внутренний специализированный протокол связи харнесса с *нашими* модулями.**
Это **не переделка MCP** и не замена: MCP остаётся для **сторонних** серверов
(blender, hf, unity, test), QCP — для **наших** (Sandbox3D и будущие).

Разница в том, что QCP **заложил всю «магию» харнесса** в протокол, потому что мы
контролируем обе стороны:

| Канал харнесса (уже существует) | QCP-роль |
|---|---|
| Инструменты (request/response) | базовое; **0..N бинарных фреймов** в response (опционально) |
| Perceptual action (браузер пушит скрин в ответ) | бинарные фреймы авто-прикрепляются как картинки |
| Внешний wake (pigeon/mail/detach) | `event` → wake-политика → **существующий** `Heartbeat.Wake` |
| `<state>` / доска анонсов (pull, per-render) | `QcpStateAnnouncer` тянет текущее состояние модуля |
| Shelf (short/long desc, activate/deactivate) | **QCP-модуль = внешний shelf** |
| Диагностика (stderr-насос, «ничего не глотать молча») | stderr → logs + tail + доска анонсов; crash → kill + опциональный рестарт |

**Главный инсайт:** для агента нет разницы между «внутренним» shelf (browser, desktop)
и «внешним» (Sandbox3D по QCP) — оба видны в таблице shelf, оба активируются, оба
возвращают perceptual action.

---

## 1. Почему QCP, а не MCP

MCP — правильный **базовый транспорт** (stdio/JSON, уже поддерживается харнессом), но:

- **Однонаправленный** (client→server): модуль не может *инициировать* контакт.
  Харнесс уже имеет «wakeup» (внешний сигнал будит чат); MCP его не экспонирует.
- **Аварийный для бинарного:** наблюдения (рендеры) — base64-in-JSON, а не
  first-class фреймы.
- **Состояние — имплицитное:** сервер держит state, но это не протокольная концепция
  (нет snapshot/branch/diff).
- **Нет shelf-метаданных:** MCP не описывает группу инструментов short/long для
  интеграции в shelf.

QCP добавляет ровно это, **не заменяя** транспорт и tool-модель MCP.

### 1.1 MCP vs QCP — разделение ролей

| | **MCP** | **QCP** |
|---|---|---|
| Для кого | **сторонние** серверы | **наши** модули |
| Протокол | открытый стандарт (JSON-RPC 2.0) | внутренний (свой framing) |
| Направления | client→server | client→server **и** server→client (events) |
| Бинарные | base64-in-JSON | first-class фреймы (0..N) |
| Wake | нет | есть (кормит существующий wake) |
| Ambient state | нет | есть (IStateAnnouncer) |
| Shelf | нет | есть (capabilities → shelf) |
| Chat GUID | `session_id` (HTTP) | `chat` в каждом request |

В харнессе будет **два клиента**: `McpClient` (уже есть, `Core/Mcp/`) и `QcpClient`
(новый, `Core/Qcp/`). QCP может быть более opinionated, потому что ему **не нужна**
wire-совместимость с чужими клиентами.

---

## 2. Транспорт и framing

### 2.1 Транспорт

- **stdio** — основной транспорт: харнесс запускает процесс модуля и говорит с ним через
  stdin/stdout (тот же паттерн, что stdio-MCP: запуск, kill дерева при сбое; авто-рестарт —
  opt-in, см. §11.2).
- **TCP** (2026-12-06): `QcpServerConfig.Url = tcp://host:port` — харнесс подключается
  как **клиент** к модулю, который слушает на этом адресе. Протокол транспорт-агностичен
  (кадры на `Stream`), поэтому framing/envelope/binary/events/reverse-query не меняются.
  Модуль в TCP-режиме может жить на другой машине (remote-модуль); для доступа через
  интернет — WebSocket + CF-туннель (см. ниже), т.к. туннель не прокидывает сырой TCP.
  Demo-модуль: `qcp_test_server.py --tcp [port]` (порт 0 → ОС назначит свободный;
  фактический печатается в stderr как `TCP-LISTENING <port>`).
- **WebSocket** (2026-12-07, R6b): `QcpServerConfig.Url = ws://host:port` или `wss://host:port` —
  харнесс по-прежнему клиент, но кадры QCP едут **бинарными WS-сообщениями**. Адаптер `WsStream`
  заворачивает WebSocket в `Stream`, поэтому framing/envelope/binary не меняются (один WS-кадр
  = один QCP-кадр; запись буферизуется и слётся одним сообщением на Flush). Нужен для
  **Cloudflare quick tunnel**: туннель говорит HTTP/WS (не сырой TCP), поэтому remote-модуль
  держит WS-сервер (`--wsport`, дефолт 8768, бинд 127.0.0.1), а cloudflared прокидывает публичный
  `wss://<random>.trycloudflare.com` на него. Токен-гейт (auth-кадр, §5.2) работает и поверх WS.
- Named pipe — не планируем (TCP покрывает и локальный случай).

### 2.2 Framing (кадры на потоке)

Весь поток — **length-prefixed кадры** (не NDJSON). Это осознанный выбор: wire-
совместимость с чужими MCP-клиентами нам **не нужна** (QCP — внутренний протокол),
а length-prefixed даёт бинарным фреймам место на том же потоке без side-канала.

```
[4-byte LE length][1-byte kind][payload]
```

- `length` — число байт в `payload` (без 5-байтового заголовка).
- `kind`:
  - `0x01` **JSON** — payload = UTF-8 JSON-огибающий (envelope, §3).
  - `0x02` **BIN** — payload = бинарный фрейм (§4).

Кадр — атомарная единица: читатель знает ровно, где начинается и заканчивается
сообщение. Никаких «чужих строк на stdout» — весь stdout модуля — кадры QCP.
(Диагностика — по **stderr**, как в MCP.)

### 2.3 Почему не NDJSON + side-TCP

Рассматривался вариант «NDJSON + JSON-RPC `qcp/*` + бинарь по side-TCP» ради
wire-совместимости с MCP. Отклонён: side-канал = подключение, порты, безопасность,
firewall — куча лишнего для протокола, где обе стороны наши. Length-prefixed на
одном потоке проще и самодостаточен.

---

## 3. JSON-огибающий (envelope)

Все JSON-кадры — один формат:

```json
{
  "id":    "msg-123",
  "type":  "request" | "response" | "event" | "state" | "capabilities",
  "ref":   "msg-122",
  "chat":  "523105e8b25e42529bfd1ab8f4481d54",
  "name":  "add_object",
  "payload": { },
  "binary_refs": ["bin-1"]
}
```

| Поле | Обяз. | Значение |
|---|---|---|
| `id` | да | уникальный id сообщения (uuid или `msg-N`). |
| `type` | да | `request` (harness→module), `response` (module→harness), `event` (module→harness, инициативный), `state` (module→harness, ambient), `capabilities` (module→harness, при коннекте). |
| `ref` | для `response` | id `request`, на который отвечает. |
| `chat` | да (harness→module) | **GUID чата** (см. §9). Даёт модулю дифференцировать чаты. |
| `name` | для `request`/`response`/`event` | имя tool (request/response) или имя event (event). |
| `payload` | да | JSON-payload (содержимое tool / event / state). |
| `binary_refs` | нет | id бинарных фреймов, прикреплённых к сообщению (см. §4). |

**`chat` — в каждом request.** Это ключ к per-chat state/branches (§9): модуль видит,
от какого чата пришёл запрос, и может держать раздельное состояние.

---

## 4. Бинарные фреймы (0..N, опционально)

Рендеры и другие бинарные наблюдения — **не** base64-in-JSON, а отдельные BIN-кадры
на том же потоке.

### 4.1 Формат BIN-кадра

Payload BIN-кадра (`kind=0x02`):

```
[1-byte mime tag][2-byte LE id_len][id (UTF-8)][raw bytes]
```

- `mime tag`: `1`=png, `2`=glb, `3`=obj, `4`=stl, `5`=txt, `0`=unknown.
- `id`: короткая строка (например `bin-1`), на которую ссылается `binary_refs`
  в JSON-огибающем.

### 4.2 Привязка к сообщению

Ответ с двумя картинками = **1 JSON-кадр + 2 BIN-кадра**:

```
[4-byte len][0x01]  { "type":"response", "id":"msg-7", "ref":"msg-5",
                      "name":"render", "binary_refs":["bin-1","bin-2"], ... }
[4-byte len][0x02]  [0x01][2]["bin-1"][PNG bytes]
[4-byte len][0x02]  [0x01][2]["bin-2"][PNG bytes]
```

Читатель сопоставляет BIN-кадры с огибающим по `id` в `binary_refs`. Порядок на
потоке не важен (привязка по id, а не по позиции).

### 4.3 Семантика

- **0..N фреймов в любом response** — бинарные наблюдения **исключительно
  опциональны**. Ответ без картинок — это просто обычный ответ (отдельного
  «уровня» не существует).
- Харнесс авто-прикрепляет BIN-фреймы как картинки в сообщение tool-ответа
  (тот же паттерн, что browser shelf со скриншотами). Это **perceptual action**:
  агент не просит «покажи результат» — он приходит автоматически.
- MIME-тег определяет, как харнесс прикрепляет (png → картинка, glb/obj/stl → файл-
  артефакт, txt → текст).

---

## 5. Handshake и capabilities

При коннекте модуль **первым** шлёт `capabilities` (до первого tool-вызова):

```json
{
  "type": "capabilities",
  "name": "sandbox3d",
  "version": "0.1.0",
  "tools": [
    { "name": "add_object",  "description": "Добавить примитив",
      "input": { "type":"object", "properties": { "type":{"type":"string"} } } },
    { "name": "render",      "description": "Рендер сцены",
      "input": { "type":"object", "properties": { "view":{"type":"string"} } } }
  ],
  "events": [
    { "name": "render.ready",  "wake": true,  "description": "Рендер готов" },
    { "name": "sim.step_done", "wake": false, "description": "Шаг симуляции" },
    { "name": "error",         "wake": true,  "description": "Ошибка модуля" }
  ],
  "state": { "branchable": true, "snapshots": true, "max_objects": 1000 },
  "shelf": {
    "short": "3D-моделирование: примитивы, extrude, bevel, render",
    "long":  "Полное описание для activate_shelf: что модуль умеет, когда
              активировать, какие tools возвращает."
  }
}
```

Харнесс читает это **до первого вызова** и знает:
- какие **tools** есть (и их JSON-schema) → регистрирует в shelf;
- какие **events** модуль может эмитить и **wake-политика** каждого;
- поддерживает ли модуль **state management** (`branchable`/`snapshots`);
- **shelf-метаданные** (short/long) для таблицы shelf и `activate_shelf`.

> **Capabilities — базовый функционал** (аналог `initialize` в MCP), а не «экстра QCP».
> Не выносится как отдельная фича — это точка старта любого подключения.

### 5.1 Wake-политика (declarative)

Каждый event декларирует `wake: true/false` в capabilities. Харнесс может
**переопределить** через конфиг. Жёсткое правило: **`error` будит всегда**
(не зависит от декларации).

### 5.2 Аутентификация (auth-кадр, R6a)

Модули, требующие токен (remote с ручным гейтом), проверяют клиента по **auth-кадру**,
который harness отправляет сразу после коннекта — до capabilities:

```json
{ "id": "auth-1", "type": "auth", "payload": { "token": "<секрет>" } }
```

- **Модуль без токена** auth-кадр не ждёт и не проверяет — старые клиенты/модули
  работают как раньше (обратная совместимость).
- **Модуль с токеном** читает первый кадр и ждёт `type="auth"` (таймаут ~10с). Нет
  кадра / не-JSON / несовпадение → модуль шлёт `error`
  (`{ "type": "error", "payload": { "code": -1, "message": "…" } }`) и рвёт сокет.
- **Харнесс** на `error` в хендшейке фейлит коннект с текстом модуля (а не ждёт
  15-секундного таймаута). Токен — `QcpServerConfig.Token` (settings.json).
- Семантику токена определяет **модуль** (протокол лишь переносит строку): remote
  сверяет его с гейтом, который владелец активировал вручную (remote/README.md, R6a).
  По TCP токен идёт открытым текстом — годится для localhost и CF-туннеля (TLS на
  edge); «голый» TCP напрямую в интернет без туннеля — нельзя.

> `auth` — extension хендшейка, а не новый тип сессии: capabilities по-прежнему
> шлёт модуль первым, уже после успешной auth-проверки.

---

## 6. Events и wake

### 6.1 Event

Модуль может эмитить `event` **в любой момент** (не только в ответ на request):

```json
{ "id": "ev-1", "type": "event", "name": "render.ready",
  "payload": { "scene": "base", "note": "extrude applied" },
  "binary_refs": ["bin-5"] }
```

Имя event — `domain.thing`: `build.finished`, `render.ready`, `sim.step_done`,
`error`, `state.changed`.

### 6.2 Wake-роутинг (кормит существующую систему)

**QCP не изобретает wake** — он **кормит** уже существующую систему пробуждений
(тот же паттерн, что pigeon-mention, mail, detach):

```
модуль эмитит event
  → QcpClient получает event
  → wake-политика (declarative + конфиг + "error всегда"):
      wake=true  → HeartbeatController.Wake(prompt)   // существующий
      wake=false → ambient / log-only
```

`prompt` для wake включает имя event + payload + пути к сохранённым BIN-фреймам.
`Heartbeat.Wake` принимает только текст, поэтому бинарники события пишутся в
`<session>/artifacts/qcp/events/` (без сессии — `logs/qcp/events/`), а в промпт
попадают пути с подсказкой открыть через `load_image`. Wake идёт в **тот чат**, чей
GUID был в последнем request этого модуля
(см. §9) — или в main, если модуль привязан к main.

### 6.3 Что происходит при wake=false

- **Ambient:** если event несёт состояние (см. §7) — обновляет ambient-строку,
  видимую в state-блоке.
- **Log-only:** просто пишется в лог (агент не видит). Высоко-частотные события
  (`sim.step_done` на 60 Гц) — сюда; см. backpressure §10.

---

## 7. Ambient state (pull, per-render)

> **Механика анонсов харнесса (важно, не путать с push):**
> - `IStateAnnouncer` — **pull**-интерфейс: `GetAnnounces()` вызывается **при каждой
>   сборке state-блока**. Анонсер отчитывается о **состоянии на момент рендера**
>   (как pigeon-счётчик «new: 3»). Пустой список = тишина в этом рендере.
>   Явная проводка в композиционном корне (`Main.cs`).
> - `AnnouncementBoard` — статичная push-мусорка (escape hatch) для кода, который
>   НЕ реализует `IStateAnnouncer`. Thread-safe, дрейнится `BoardAnnouncer` при
>   рендере, кап 50, чистится на смене сессии.
>
> Формат строки: `метка: сообщение` (≤200 символов, одна строка).

**QCP-ambient = `QcpStateAnnouncer : IStateAnnouncer`**, который при каждом рендере
**тянет текущее состояние модуля** (не «модуль пушит строку», а «харнесс спрашивает
модуль, что у тебя»).

### 7.1 Как модуль держит state

Модуль держит короткую строку состояния и обновляет её через `state`-сообщение:

```json
{ "type": "state",
  "payload": { "line": "scene=base, objects=3, branch=main" } }
```

Харнесс хранит **последнюю** строку. `QcpStateAnnouncer` при рендере отчитывается:

```
qcp:sandbox3d: scene=base, objects=3, branch=main
```

Это **pull-based, per-render** — соответствует существующей механике анонсов.
Строка видна агенту **без** wake и **без** tool call.

---

## 8. Shelf-интеграция (QCP-модуль = внешний shelf)

### 8.1 Маппинг capabilities → shelf

| capabilities | shelf |
|---|---|
| `name` | имя группы shelf |
| `shelf.short` | короткое описание (таблица shelf в промпте) |
| `shelf.long` | длинное описание (для `activate_shelf`) |
| `tools[]` | tools группы (появляются в промпте при активации) |

### 8.2 Поведение

- QCP-модуль **регистрируется как shelf-группа** (наравне с `browser`, `desktop`).
- Виден в **таблице shelf** в промпте (inactive/active).
- **Активируется/деактивируется** по требованию агента (`activate_shelf`).
- При активации — tools модуля добавляются в промпт; scene state сохраняется между turns
  (держит процесс модуля).
- **Perceptual action convention:** каждый tool-ответ включает 0..N BIN-фреймов
  (авто-прикреплены как картинки).

> **Примечание:** текущая shelf-система **не имеет внешних tools** (все внутренние),
> потому что не было приличного протокола для внешних. **QCP — и есть ответ.**
> Перенос shelf на внешние модули (или гибрид) — отдельная итерация, но QCP даёт
> для неё фундамент.

---

## 9. Chat GUID (per-chat дифференциация)

Каждый `request` от харнесса к модулю несёт `chat` — **GUID чата**.

- Даёт модулю **дифференцировать чаты**: per-chat state/branches, когда понадобится
  (multi-agent, open question из старой спеки).
- Аналог `session_id` в HTTP-MCP.
- **MVP:** модуль может игнорировать `chat` (один чат — одно состояние).
- **Потом:** модуль держит раздельное состояние на GUID (ветки на чат).

Wake от модуля рутится в чат, чей GUID был в последнем request (§6.2).

---

## 9.1 Reverse query (модуль → harness, §12)

Двусторонняя информационная связанность: модуль может **спросить** состояние harness'а
(read-only), а не только получать tool-вызовы и шлать events/state.

```
module → harness:  {"id":"q-1", "type":"query", "name":"chat.status", "payload":{...}}
harness → module:  {"id":"r-1", "type":"response", "ref":"q-1", "payload":{"busy":false}}
```

- **Только read-only состояние** — модуль НЕ управляет harness'ом (не делает его
  придатком). Query-типы декларативны, payload — snapshot состояния.
- **Query-типы (MVP):**
  | name | payload ответа |
  |---|---|
  | `chat.status` | `{"busy": bool}` — агент в ходе или idle |
  | `chat.focused` | `{"sessionId": "...", "busy": bool}` — активный чат |
  | `chat.list` | `[{"sessionId","busy","role"}]` — все чаты |
- **Зачем модулю:** «не перебивать» (эмитить wake только если idle), маршрутизировать
  output в нужный чат, понимать контекст. Не обязательно пользоваться — иногда полезно.
- **Безопасность:** неизвестный name → `{"error": ...}` (модуль не виснет). Handler
  регистрируется композиционным корнем (`QcpService.RegisterQueryHandler`), как wake.

---

## 10. State management (capability-gated)

Если `capabilities.state.branchable`/`snapshots` = true, модуль экспонирует tools:

- `snapshot` → `snapshot_id` (модуль сохраняет текущий стек/состояние).
- `restore snapshot_id` → откат к состоянию.
- `branch name` → форк в именованную ветку; `branch_id`.
- `switch_branch branch_id` → смена активной ветки.
- `diff a b` → разница (список ops).

Если модуль **не** поддерживает — этих tools **просто нет** (capability-gated).
Для Sandbox3D это ядро (аддитивный стек операций); для других модулей — опционально.

---

## 11. Диагностика и lifecycle

Принцип харнесса: **«ничего не глотать молча»** (тот же, что в `McpClient`).

### 11.1 stderr

- **stderr** модуля — его диагностический канал (по протокол только stdout-кадры).
- Каждое stdio-подключение поднимает фоновый насос: полный захват в
  `logs/qcp/<модуль>.stderr.log` (ротация при 1 МБ) + хвост в памяти для ошибок.
- Чужие/неожиданные кадры stdout (мусор) → `DiagnosticsLog`, первый случай — на
  доску анонсов.

### 11.2 Crash / lifecycle

- Любой сбой после старта → **kill дерева** (нет осиротевших процессов).
- В текст ошибки — код выхода, хвост stderr, путь к полному логу.
- **Авто-рестарт — opt-in, по умолчанию выключен** (`QcpServerConfig.AutoRestart`).
  Причина: QCP-модуль — наш собственный процесс, который мы сами пересобираем. При
  разработке агент гасит модуль перед ребилдом — безусловный авто-рестарт поднимал бы
  его обратно и мешал сборке.
- Включённый авто-рестарт — фоновый supervisor в `QcpServerManager`: раз в 5 с читает
  **свежие** настройки и переподключает модули с `AutoRestart=true` (backoff 15 с после
  неудачи, анонс «переподключён» на доску анонсов). Выключение флага в настройках
  останавливает воскрешение со следующего тика — «просто выключить» достаточно.
- **Ручное отключение подавляет рестарт.** `DisconnectAsync` (инструмент `qcp_disconnect`,
  кнопка в UI, внутренние вызовы) помечает модуль как остановленный вручную; supervisor его
  не трогает, пока не будет явного `ConnectAsync`/`qcp_reload`.
- Состояние модуля при рестарте — на совести модуля (persist/restore, если
  поддерживает).

---

## 12. Backpressure

Высоко-частотные события (`sim.step_done` на 60 Гц) не должны заваливать wake/state.

- **MVP:** модуль сам **батчит/коалесит** перед эмитом (не шлёт каждое событие).
- `wake=false` события — log-only (агент не видит), так что завалить промпт они
  не могут.
- Детали (окна коалесинга, лимиты) — **defer**, решать при реализации конкретного
  модуля.

---

## 13. Out of scope (явное)

Это **внутреннее** харнесса; модуль в это **не лезет**:

- **Memory** (`memory_add`, associative recall) — нет.
- **TODO** (список, owner-редактируемый) — нет.
- **Subagents** (`spawn_subagent`) — нет.
- **Owner-вложения** (файлы в сообщения) — нет.
- **Context management / compaction** — нет.

Модуль — **периферийное устройство**: оно говорит tools/events/state, но не
управляет памятью, TODO или контекстом агента.

---

## 14. План реализации

Каждый шаг — тестируем и даёт фидбек.

### 14.1 Phase 4.0 — спека (этот документ)
- [x] Wire format (length-prefixed frames), envelope, binary frames.
- [x] Handshake + capabilities.
- [x] Wake-роутинг, ambient state, shelf-маппинг, chat GUID, диагностика.
- [ ] (по желанию) пример сессии end-to-end в псевдо-коде.

### 14.2 Phase 4.1 — `QcpClient` + юнит-тесты — *DONE (2026-11-26)*
- [x] `Core/Qcp/QcpClient.cs`: framing (read/write кадров), envelope, binary frames,
      event pump. (+ `QcpFrame.cs`, `QcpModels.cs`, `QcpServerConfig.cs`.)
- [x] Юнит-тесты: framing round-trip, envelope parse, binary-привязка по id,
      0..N фреймов. (11 тестов, `QcpClientTests`.)
- [x] Тестовый модуль `qcp_test_server.py` (echo, counter, генерация PNG, эмит
      events) — по аналогии с `mcp_test_server.py`.

### 14.3 Phase 4.2 — интеграция в харнесс — *DONE (2026-11-27)*
- [x] Конфиг: `AppSettings.QcpModules` (List<QcpServerConfig>, рядом с McpServers).
- [x] `QcpServerManager` (lifecycle, опциональный авто-рестарт, без lazy-reconnect, namespaced тулы) + `QcpService` (static holder, init/shutdown, ReRegisterTools).
- [x] `QcpStateAnnouncer` в композиционном корне (Main.cs, StateBlockBuilder).
- [x] Shelf-регистрация: `ToolGroup.Qcp` (enum), `QcpModuleRow` + QCP Modules table в промпте, `QcpToolRegistrar` (namespaced `{module}_{tool}`), `qcp_status`/`qcp_reload`/`qcp_disconnect`.
- [x] Wake-роутинг: `QcpService.RegisterMain` (паттерн MailMonitor) → `EventReceived` → wake-политика → `Heartbeat.Wake`.
- [x] App: init/shutdown в App.xaml.cs, ReRegisterTools-хук + RegisterQcpTools в MainViewModel.
- **MVP-решения Phase 4.2:**
  - Wake рутится в **main-окно** (QCP-модуль — процессный ресурс, как почта). Per-chat по chat GUID — future.
  - Бинарные фреймы (рендеры) tool-ответа **пишутся в файлы** `<session>/artifacts/qcp/` и возвращаются путями (агент видит через load_image). Полное авто-прикрепление в пузырь tool-ответа — Phase 4.3.
  - **Грабля:** имя модуля **не может содержать `_`** (namespaced-тул `{module}_{tool}` парсится по первому подчёркиванию; то же ограничение, что в MCP). `QcpServerManager` бросает явную ошибку при коннекте с `_` в имени.

### 14.4 Phase 4.3 — end-to-end — *частично DONE (2026-11-27, live-тест в харнессе)*
- [x] Агент активирует QCP-shelf → видит tools (`qcp_reload` → 6 tools).
- [x] Агент вызывает tool → получает **бинарный PNG (авто-прикреплён)**: `ToolExecutionResult.AttachmentPaths` + `AgentLoop` → `MessageMetaStore.AddArtifact`. `qcpdemo_png` (1) и `qcpdemo_multi_png` (2) — рендеры видны в пузыре tool-ответа.
- [x] Ambient state виден в state-блоке (`qcp:qcpdemo: ...`).
- [x] Спонтанное событие (module-initiated, wake=true) — реализовано в тест-сервере (env `QCP_SPONTANEOUS=1`).
- [x] Спонтанное событие (module-initiated, wake=true) — реализовано в тест-сервере (env `QCP_SPONTANEOUS=1`). Бинарные фреймы события сохраняются в `<session>/artifacts/qcp/events/`, пути идут в wake-промпте (Heartbeat.Wake принимает только текст — авто-вложения, как у tool-ответов, нет).
- [ ] Wake: спонтанное событие будит **idle** агента (нужен idle-момент; busy-гвард проверен — во время хода не будит).
- [x] Crash модуля → kill + опциональный авто-рестарт (`AutoRestart`, по умолчанию выключен; ручное отключение подавляет) + анонс. Покрыто тестами `QcpServerManagerTests`.
- [x] Устойчивость read-loop: битый payload/envelope пропускается per-message, соединение не падает; сбор BIN не блокирует loop (таймаут 10 с); запись кадров сериализована.

### 14.5 Phase 4.4 — (опционально) миграция Sandbox3D — *DONE (2026-11-30, переезд в qcp/modules/ — 2026-12-06)*
- [x] Sandbox3D с plain MCP на QCP (бинарные рендеры, events, state).
- [x] Только когда захотим — QCP самодостаточен без Sandbox3D.

---

## 15. Решения (decision log)

| # | Решение | Обоснование | Дата |
|---|---|---|---|
| 1 | **QCP ≠ MCP, а добавлен рядом** | MCP — для сторонних (стандарт), QCP — для наших (специализированный). Два клиента в харнессе. | 2026-11-26 |
| 2 | **Length-prefixed framing на stdio** | Проще и самодостаточен; wire-совместимость с MCP не нужна (обе стороны наши). Бинарь на том же потоке, без side-TCP. | 2026-11-26 |
| 3 | **Бинарные фреймы 0..N, опционально** | Ответ без картинок — обычный ответ. Перceptual action: картинки авто-прикрепляются. | 2026-11-26 |
| 4 | **Wake — кормит существующую систему** | QCP не изобретает wake; `event` → `Heartbeat.Wake` (паттерн pigeon/mail/detach). | 2026-11-26 |
| 5 | **Ambient = pull (IStateAnnouncer)** | Соответствует механике анонсов: `QcpStateAnnouncer` тянет state модуля per-render, не push. | 2026-11-26 |
| 6 | **QCP-модуль = внешний shelf** | Capabilities → shelf (short/long, tools, activate). Для агента нет разницы внутренний/внешний shelf. | 2026-11-26 |
| 7 | **Chat GUID в каждом request** | Per-chat дифференциация (state/branches). Аналог `session_id` в HTTP-MCP. | 2026-11-26 |
| 8 | **State management — capability-gated** | Модуль сам декларирует `branchable`/`snapshots`; нет — tools нет. | 2026-11-26 |
| 9 | **Диагностика «ничего не глотать молча»** | stderr → logs + tail + доска анонсов; crash → kill + диагностика. Рестарт — отдельное решение (#16). Паттерн McpClient. | 2026-11-26 |
| 10 | **Memory/TODO/subagents — out of scope** | Внутреннее харнесса; модуль — периферия, не управляет памятью/контекстом. | 2026-11-26 |
| 11 | **QCP = отдельная полка `ToolGroup.Qcp` (не dynamic groups)** | ToolGroup — фиксированный enum; каждый модуль своей полкой потребовал бы dynamic groups (ломка shelf-системы). Делаем как MCP: одна полка `qcp`, namespaced `{module}_{tool}`, QCP Modules table. Per-module-shelf — future. | 2026-11-27 |
| 12 | **Wake рутится в main-окно (MVP)** | QCP-модуль — процессный ресурс (как почта), не per-session. Per-chat роутинг по chat GUID — future enhancement. | 2026-11-27 |
| 13 | **Рендеры tool-ответа → авто-прикрепление** | Динамические тулы (ToolEntry) не имеют FinalizeAsync (как browser AgentTool). Решение: `ToolExecutionResult.AttachmentPaths` + `AgentLoop` прикрепляет через `MessageMetaStore.AddArtifact` после добавления tool-сообщения. Бинари → файлы `<session>/artifacts/qcp/`, пути → AttachmentPaths. Работает как browser (рендер в пузыре). | 2026-11-27 |
| 14 | **Имя модуля без `_`** | Namespaced-тул `{module}_{tool}` парсится по первому `_` (то же, что MCP). `_` в имени ломает роутинг — явная ошибка при коннекте. | 2026-11-27 |
| 15 | **Reverse query (модуль → harness)** | Двусторонняя информационная связанность: модуль спрашивает read-only состояние (chat.status/focused/list). НЕ управление — harness не становится придатком. `query`-кадр → `response` (ref). Handler — `QcpService.RegisterQueryHandler` (зеркало wake). | 2026-11-27 |
| 16 | **Авто-рестарт — opt-in и выключен по умолчанию** | QCP-модуль — наш процесс, который пересобирают; безусловный рестарт мешает разработке (агент гасит модуль, он «восстаёт»). Флаг `QcpServerConfig.AutoRestart`, supervisor читает свежие настройки каждый тик; ручное отключение подавляет рестарт до явного `ConnectAsync`. | 2026-12-06 |
| 17 | **Read-loop не блокируется на BIN и терпит битые сообщения** | Старая сборка бинарей читала кадры внутри диспатча (потерянный BIN вешал tool-вызов и loop), а исключение из одного payload убивало соединение. Теперь ожидание BIN по id с таймаутом 10 с, per-message try/catch, битый envelope пропускается. | 2026-12-06 |
| 18 | **Запись кадров сериализована** | `request` пишется из потока tool-вызова, `response` на reverse query — из read-loop; без блокировки заголовок/тело кадров могли перемешаться. Один `SemaphoreSlim` на запись. | 2026-12-06 |

---

## 16. Open questions

1. **Формат id BIN-фреймов** — `bin-N` (порядковый) vs uuid. MVP: `bin-N` (короче).
2. **Wake-роутинг при multi-chat** — в какой чат рутится event, если модуль
   обслуживает несколько? (Предложение: чат последнего request; main — fallback.)
3. **Версионирование протокола** — поле `version` в capabilities; политика
   несовместимых версий (отказ/деградация). Решать при первом реальном модуле.
4. **Backpressure-детали** — окна коалесинга, лимиты. Defer.
5. **Бинарь в request** (агент→модуль, например «вот референс-картинка») —
   envelope уже несёт `binary_refs` в любом направлении, но MVP не использует.
   Defer.
