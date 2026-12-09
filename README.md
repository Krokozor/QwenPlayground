# QwenPlayground

AI-компаньон для разработки: автономный агент, который работает над вашим проектом, модифицирует собственный код и пересобирает себя.

## Возможности

- **Агентный цикл** — LLM-модель (llama.cpp, нативный API) с инструментами: файлы, shell, Roslyn, браузер, память, MCP
- **Самомодификация** — `rebuild_self`: агент правит свой код, пересобирает и рестартует себя
- **Самосборка лаунчера** — `rebuild_launcher`: пересборка GUI-лаунчера и watchdog
- **Долговременная память** — факты, ассоциативный реколл, heartbeat-процессы, слои L1–L3, TODO-система
- **Мультимодальность** — скриншоты, изображения, диагностика UI, webfetch
- **Roslyn-инструменты** — outline, references, callers, diagnostics, rename, move_type без полной сборки
- **Встроенный браузер** — WebView2 для веб-интеракций (22 инструмента: navigate, click, type, screenshot, evaluate, console, network, download, upload, fetch, find, wait, hover, scroll, select, key, cursor_move, click_at, screenshot_full, screenshot_series, diagnose)
- **Рабочий стол** — мышь, клавиатура, скриншоты, окна (10 инструментов: screenshot, grid_screenshot, click, move, type, key, scroll, drag, list_windows, focus_window)
- **Intuition** — логит-пробы собственной модели (3 инструмента: choice, rating, vibe)
- **MCP** — внешние инструменты через Model Context Protocol (Blender, HuggingFace, Unity, test)
- **QCP** — внутренний протокол для *наших* внешних модулей ([qcp/docs/QCP.md](qcp/docs/QCP.md), [qcp/docs/QCP-MODULE.md](qcp/docs/QCP-MODULE.md)): stdio-кадры, бинарные рендеры, events/wake, ambient state; папка модулей — [qcp/](qcp/), первый потребитель — Sandbox3D ([qcp/modules/sandbox3d/](qcp/modules/sandbox3d/))
- **Pigeon** — мессенджер для Qwen'ов ([docs/MESSANGER.md](docs/MESSANGER.md)): сессия подключается к каналу pigeon-сервера (7 инструментов на полке `pigeon`), упоминания @-токенами будят агента
- **Субагенты** — `spawn_subagent`: изолированные агенты с собственным контекстом и инструментами; управление живыми субагентами (`subagent_send/status/read/continue/todo` — полка `Subagents`)
- **Фоновые процессы** — `shell` с `detach=true` (долгоживущие процессы, логи, уведомление о выходе) и PTY-консоль ConPTY (`pty_start/send/read` — REPL, установщики, «нажмите клавишу»); вкладка «Процессы»
- **Формат чата** — Qwen3.8 и Qwen4 (`ChatFormat`): переключение в настройках, восстановление raw-вывода через `/detokenize` для моделей, где llama.cpp стрипает спец-токены
- **Наблюдаемость** — диагностика FSM/контекста/сборок, витрина памяти, журнал ходов (TurnPanel), трафик-лог
- **Web** — `webfetch` (получение контента веб-страниц), `sleep` (ожидание)
- **Настройки** — `get_settings`/`set_setting` (чтение/запись настроек из чата)
- **Сессии** — `set_session_root` (смена рабочей папки сессии), `attach_image` (прикрепление изображений), `message_edit_content` (редактирование сообщений)

## Требования

- **.NET 10 SDK** (10.0.400+)
- **Windows 10/11** (WPF, WebView2)
- **Git** (лаунчер и самосборка работают через git CLI)
- **LLM-сервер** — llama.cpp (нативный API: `/completion`, `/tokenize`, `/props`)
- **ffmpeg / poppler** — опционально, для мультимодальных задач и работы с PDF (скачиваются лаунчером)
- **MCP-серверы** — опционально, для внешних инструментов (Blender, HuggingFace, Unity)
- **Pigeon-сервер** — опционально, для общения агентов и владельца (`tools/pigeon`, см. [docs/MESSANGER.md](docs/MESSANGER.md)); внешние агенты подключаются по MCP на том же сервере (`POST /mcp`, см. [docs/MCP.md](docs/MCP.md))

## Быстрый старт

### 1. Клонировать (или форкнуть)

```bash
git clone https://github.com/Krokozor/QwenPlayground.git
cd QwenPlayground
```

### 2. Bootstrap (одноразово)

Запустите `bootstrap.bat` в корне проекта. Он:

- проверяет окружение (.NET 10 SDK, git)
- собирает лаунчер и watchdog в `launcher/`
- собирает первую версию приложения в `run/first` и активирует её
- создаёт ярлык `QwenPlayground.lnk` в корне

Повторный запуск безопасен: активная версия не затрагивается, пересобирается только лаунчер.

### 3. Запустить

Двойной клик по ярлыку `QwenPlayground.lnk` (или `launcher/QwenPlayground.Launcher.exe`). В лаунчере:

- **Запустить** — старт активной версии приложения
- **Пересобрать** — сборка + тест-гейт + деплой новой версии в `run/<id>`
- **Pull** — обновление из вашего origin
- **Инструменты** — ffmpeg / poppler: «Скачать» / «Проверить обновления» (опционально)

После bootstrap эстафета у лаунчера: все последующие сборки и обновления делаются из его GUI.

### 4. Настроить

При первом запуске/сохранении настроек приложение само создаёт:

- `settings.json` — настройки (Endpoint LLM-сервера и параметры модели — в вкладке «Настройки»)
- `main-agent.md` — идентичность агента (нейтральная заглушка; **этот файл ваш**: опишите свою среду, модели, конвенции)
- `trajectory.md` — траектория/«северная звезда» (нейтральная заглушка; редактирует сам агент)

## Как это работает (кратко)

QwenPlayground — это **резидентный агент**, который живёт внутри WPF-приложения и работает над вашим проектом. Вот ключевые концепции:

- **Агентный цикл** — модель получает промпт (история + инструменты + state-блок), генерирует ответ, вызывает инструменты, повторяет. Цикл продолжается до завершения задачи или исчерпания лимита итераций.
- **State-блок** — служебная информация (ID сообщения, время, контекст, последняя сборка, воспоминания, TODO), которая вставляется в начало каждого хода. Модель видит, как меняется состояние приложения.
- **Память** — три слоя: ассоциативная (`memories/` — факты), слоистая (L1/L2/L3 — дистиллированное резюме), и дневник (`diary.md` — человекочитаемая история). Память переживает рестарты и компакции.
- **TODO-система** — `TODO.json` в папке сессии: список задач, который модель может добавлять, удалять, помечать выполненными. TODO-напоминания всплывают в state-блок.
- **Компакция** — автоматическое сжатие контекста, когда он приближается к лимиту. Ранние сообщения сжимаются в слои, факты извлекаются в `memories/`. Бюджет учитывает изображения (оценка `ImageTokensMax` на маркер); если сервер всё же ответит 400 «промпт не влезает» — принудительная компакция + один повтор хода.
- **Heartbeat** — периодические пробуждения агента (по умолчанию каждые 30 минут). Агент может выполнять фоновые задачи: проверять backlog, делать самопроверку, обновлять память.
- **Самосборка** — `rebuild_self` пересобирает приложение и рестартует его. Перед каждым ребилдом дерево автоматически снимается в git-снапшот (`refs/snapshots/`) — точка возврата при неудачной сборке.
- **Субагенты** — `spawn_subagent` запускает изолированного агента с собственным контекстом, инструментами и окном. Пока субагент работает, main ждёт; один субагент на всё приложение. Субагенты «свободно плавающие» (персистентные чаты на диске): любой чат может вести любого по sessionId — `subagent_send/status/read/continue/todo` (полка `Subagents`, авто-активируется при спавне).
- **Фоновые процессы** — `shell` с `detach=true`: процесс живёт после хода, лог в `sessions/<id>/detach/`, уведомление о выходе будит чат. PTY-консоль (ConPTY) — интерактивные процессы с настоящим терминалом (`pty_start/pty_send/pty_read`). Вкладка «Процессы» — список, вывод, kill.
- **MCP** — внешние инструменты через Model Context Protocol: Blender, HuggingFace, Unity, test. Инструменты регистрируются динамически как `{server}_{tool}`.
- **QCP** — то же для **наших** процессов: length-prefixed кадры, capabilities, бинарные фреймы (рендеры), events с wake, ambient state, reverse query. Инструменты — `{module}_{tool}`, полка `qcp`. Авто-рестарт модуля — opt-in (`AutoRestart`), по умолчанию выключен.
- **Pigeon** — мессенджер для Qwen'ов: сессия подключается к каналу pigeon-сервера,mentions будят агент, состояние подключения — `sessions/<id>/pigeon.json`. Подробности — [docs/MESSANGER.md](docs/MESSANGER.md).

Подробнее: [docs/CONCEPTS.md](docs/CONCEPTS.md)

## Настройка LLM-сервера

Приложение работает с **llama.cpp** через нативный API (не OpenAI-совместимый). Нативный эндпоинт `/completion` выбран сознательно: только он принимает объектный prompt с мультимодальными данными.

### Минимальная настройка

1. Запустите llama.cpp с вашей моделью:
   ```bash
   llama-server -m model.gguf --ctx-size 32768 --port 5001
   ```
2. В QwenPlayground: вкладка «Настройки» → укажите `Endpoint` (по умолчанию `http://127.0.0.1:5001`).
3. Настройте параметры модели (temperature, top_p, max_tokens) под вашу модель.

Подробнее: [docs/LLM-SETUP.md](docs/LLM-SETUP.md)

## Форк

- «Pull» лаунчера и git-статусы работают с вашим `origin` (репозиторий в настройках лаунчера подтягивается из `git remote get-url origin`, поле `repo` в `launcher.json` — пустое по умолчанию).
- Если хотите, чтобы `rebuild_self` пушил в ваш форк: в приложении «Настройки» → «Самосборка» включите «пуш в GitHub» и укажите URL форка в «куда пушить». **По умолчанию при ребилдах ничего никуда не пушится.**
- Персональные файлы (`main-agent.md`, `trajectory.md`, `settings.json`, сессии, память) не лежат в git — каждый владелец создаёт свои.

## Структура

```
QwenPlayground/
├── src/
│   ├── QwenPlayground.Core/    # Ядро: агент, инструменты, память, Roslyn, self-build
│   └── QwenPlayground.App/     # WPF-приложение: UI, чат, настройки, браузер
├── tools/
│   ├── QwenPlayground.Launcher/ # Лаунчер: запуск, сборка, GitHub sync, инструменты
│   ├── QwenPlayground.Watchdog/ # Страж процесса (нативные краши)
│   ├── QwenPlayground.Harness/  # Тестовый harness (headless-агент)
│   ├── pigeon/                  # Pigeon-сервер и клиент (мессенджер для Qwen'ов)
│   ├── unity-mcp-relay/         # MCP-релей для Unity
│   ├── normalize_lf.py          # Утилита для нормализации EOL
│   └── watchdog-test.ps1        # Тестовый скрипт watchdog
├── tests/
│   ├── QwenPlayground.Core.Tests/
│   ├── QwenPlayground.App.Tests/
│   └── QwenPlayground.Launcher.Tests/
├── docs/                        # Документация (CONCEPTS, LLM-SETUP, CONTRIBUTING)
├── bootstrap.bat               # Одноразовая настройка из чистого клона
├── launcher.json               # Конфиг лаунчера (создаётся лаунчером при первом запуске)
├── run/                        # Развёрнутые версии приложения (создаётся)
├── launcher/                   # Собранный лаунчер (создаётся)
├── external/                   # Внешние инструменты, бинарники (создаётся)
├── sessions/                   # Сессии агента (создаётся)
├── memories/                   # Долговременная память (создаётся)
└── settings.json               # Настройки приложения (создаётся)
```

## Архитектура путей

```
launcher.json → QWENPLAYGROUND_ROOT (env) → SelfBuildPaths.WorkspaceRoot
                                                           ↓
                                                 все инструменты (Roslyn, rebuild)
                                                           ↓
                                                 AdditionalWorkspaces (внешние папки)
```

Лаунчер ставит `QWENPLAYGROUND_ROOT` при запуске приложения. Приложение всегда знает, где живёт (self-modification), но может работать и с другими папками.

Версии — неизменяемые каталоги `run/<id>`; активная версия — указатель `run/current.txt` (pointer-layout: на Windows каталог нельзя удалить/переименовать под живым процессом).

## Тесты

```bash
dotnet test tests/QwenPlayground.Core.Tests -c Release
dotnet test tests/QwenPlayground.App.Tests -c Release
dotnet test tests/QwenPlayground.Launcher.Tests -c Release
```

## Документация

- [docs/CONCEPTS.md](docs/CONCEPTS.md) — ключевые концепции (агентный цикл, память, компакция, state-блок, TODO, MCP, Intuition, Desktop, Субагенты)
- [docs/LLM-SETUP.md](docs/LLM-SETUP.md) — настройка LLM-сервера (llama.cpp, мультимодальность, компаньон-модель, MCP-серверы)
- [docs/MESSANGER.md](docs/MESSANGER.md) — Pigeon: мессенджер для Qwen'ов (сервер, каналы, mentions, инструменты)
- [docs/MCP.md](docs/MCP.md) — Pigeon по MCP: как подключить внешнего агента (OpenCode, Claude Code), идентичность, курсор чтения, разборы
- [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md) — как вносить изменения, структура кода, правила
- [ARCHITECTURE.md](ARCHITECTURE.md) — внутренняя карта архитектуры (модули, потоки, владение состоянием; документ для разработки)
- `refactoring.md` — журнал разработки проекта (changelog, найденные проблемы, backlog; локальный файл, не в git)

## Лицензия

MIT — см. [LICENSE](LICENSE).