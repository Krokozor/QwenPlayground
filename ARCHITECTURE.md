# Архитектура QwenPlayground

Карта для долгосрочной разработки: из чего состоит проект, как связаны модули, кто чем
владеет и какие инварианты держат дом. Правила поведения агента — в `main-agent.md`,
история решений — в `refactoring.md` (локальный файл, не в git). Этот документ — про устройство дома.

## Общая картина

WPF-приложение (MVVM-лайт) вокруг локальной llama.cpp-модели. Резидентный агент
(main-agent) живёт в постоянной сессии и развивает приложение сам через rebuild_self.
Два слоя:

- **`src/QwenPlayground.Core`** — домен без UI: композиционный корень (`Main`),
  оркестрация хода (`TurnPipeline`), жизненный цикл сессий (`SessionController`),
  сборка промпта (`SystemPromptAssembler`), агентный цикл (`AgentLoop`),
  шаблон/парсер Qwen, инструменты, память, компакция, настройки, самосборка.
  Тестируется (Core.Tests).
- **`src/QwenPlayground.App`** — WPF-оболочка-адаптер: MainViewModel (оболочка: тонкие
  виды настроек, UI-таймеры) + ChatViewModel (пузыри, команды — LEGO-рефактор), окна,
  UI-инструменты. Тестируются чистые части (App.Tests).

Направление зависимостей строго App → Core; обратных утечек нет (реакции UI на
доменные события — через события/хуки: `UiHooks`, `ShelfState.Deactivated`,
`McpService.ReRegisterTools`).

Плюс `tools/QwenPlayground.Harness` — консольные сценарии против живого сервера;
`run/<id>/` — развёрнутые версии приложения (pointer-layout), `assets/chat_template.jinja`
— эталон шаблона Qwen.

## Модель потоков (главный инвариант)

**Весь агентный код исполняется на потоке UI**: цикл генерации, инструменты, компакция,
heartbeat, flush памяти сериализуются диспетчером. Фоновые потоки допустимы только для
I/O с возвратом через `await`. Следствия:

- shared-состояние корректно без локов; блокировки не добавлять;
- тяжёлые вычисления в Core будут фризить UI — уводить через Task.Run + await;
- параллельные ходы (будущий оркестратор) потребуют пересмотра этого пункта.

### Механический enforcement: UiThreadPolicy (2026-10-01)

Инвариант больше не держится только «по построению»: `UiThreadPolicy.Assert(context)`
(Core/Runtime, без WPF) вшит в точки мутации ядра:

- `ChatLog` — все мутаторы (Add, Clear, ReplaceAll, TruncateKeep, TrimCompactedPrefix,
  RemoveFrom, SetNextMessageId, AssignPendingIds);
- `ChatStateMachine.TryTransition` (Transition делегирует сюда);
- `MemoryStore.Save` (единая точка записи: Add и Update сходятся сюда) и `Remove`;
- `SlotUsageTracker.Record` (ход и пробы).

Шнуровка — в App (OnStartup): `UiThreadPolicy.IsUiThread = () => Dispatcher.CheckAccess()`.
Нарушение: контекст (метод + аргументы) в always-on events-лог → `InvalidOperationException`
(degradation must be loud: тихий сломанный harness хуже громкого краша). Без `#if DEBUG` —
приложение живёт в Release, и сам процесс — среда разработки (решение владельца).
В тестах и в watchdog-процессе шнуровки нет — Assert no-op. Аварийный вентиль:
`UiThreadPolicy.ThrowOnViolation = false` (только лог).

Санкционированные detach-точки (Task.Run за пределами UI-потока, осознанный дизайн —
I/O, не мутация ядра): `DesktopService` (8× Task.Run: скриншоты/мышь/клавиатура),
`ScreenshotTool`, `McpClient` (HTTP MCP-серверов). Всё, что мутирует ядро, — на UI-потоке.

## Main — композиционный корень (Core/Main)

`Main` (паттерн NekoBot) — единственный владелец графа сервисов и знание порядка
их сборки. Две группы:

- **Общие сервисы (на всё приложение)**: `Tools`, `ServerProps`, `PairsStore`,
  `Background`, `ServiceLlm`, `Lifecycle`, `Sessions`, `Heartbeat`, `Subagents`, `KvCache`.
- **Рантайм main-агента** — `ChatRuntime` (`Main.Runtime`): бандл пер-разговорных
  сервисов одного окна чата — `Log`, `ChatState`, `Compaction`, `MemorySurfacer`,
  `PromptAssembler`, `StateBlocks`, `Pipeline`, `Maintenance`, `Draft`, `Turns`, `Todo`.
  Pinned-рантаймы (окно субагента, боковые окна) — `CreatePinnedRuntime`: тот же бандл,
  общие сервисы шарятся, сессия закреплена. Публичные свойства `Main.Log`/`ChatState`/
  `Turns`/… — форварды на `Runtime` (совместимость; код ходит через `Main.Runtime`).

UI-реакции — через `UiHooks` (статус, генерация, окно драфта, heartbeat-ход,
flush памяти, меню полок, shutdown): Core не знает про WPF.

Договор конструктора: **ничего не стартует** (`Lifecycle.StartAll()` — за адаптером,
после регистрации UI-сервисов) и **не грузит сессии** (за адаптером — вид должен быть
готов). MainViewModel создаёт `Main` в конструкторе; подписки на события
(`Log.Changed`, `Sessions.SessionChanged`, `ShelfState.Deactivated`) — в ChatViewModel
(пузыри/команды переехали туда), UI-таймеры (draft/heartbeat — DispatcherTimer качают
Core-контроллеры) и UI-сервисы жизненного цикла регистрируются, затем `StartAll()`.

## Жизненный цикл приложения

`AppLifecycle` (Core/Runtime) — реестр сервисов с Start/Shutdown (`IAppService`);
остановка LIFO, каждый в своём try/catch, ошибки — в статус. Зарегистрированы
адаптером: draft-таймер (+flush при закрытии), heartbeat-таймер, синхронный flush
настроек. MainWindow: `SaveCurrent()` → `vm.Shutdown()`. Новые сервисы с состоянием
(таймеры, подписки, кэши) регистрируются здесь, а не гасятся вручную.

## Источники завершений

`ICompletionSource` (Core/Inference) — контракт над llama.cpp-клиентом: Stream/Complete/
CountTokens + LastUsage + LastStreamAborted (EOF без `stop:true` — обрыв стрима, а не
штатное завершение: AgentLoop логирует, помечает GenerationInfo, анонс на доске). Потребители (PromptPipeline, ServiceCompletionClient, AgentLoop)
принимают фабрику `Func<string, ICompletionSource>` и создают источник под живой эндпоинт.
Это шов мульти-бэкенда и тестовых заглушек (см. PromptPipelineTests); оркестратор сможет
гонять дочерних агентов на других моделях без изменения цикла.

## Владение состоянием

| Состояние | Владелец | Кто мутирует |
|---|---|---|
| Граф сервисов (композиция) | `Main` (Core/Main) | только конструктор `Main` |
| Разговор (`ChatLog`) | `Main` | TurnPipeline, ContextMaintenance, VM (откат/очистка) — только через методы лога |
| ID сообщений (счётчик) | ChatLog | лог сам; персистится в SessionData.NextMessageId |
| FSM чата (`ChatStateMachine`) | `Main` | TurnPipeline (Generating), maintenance (Compacting) |
| Вид сообщений (`Messages`) | ChatViewModel | VM; структурные изменения лога → RebuildMessageViews |
| Настройки (`SettingsStore<AppSettings>`) | синглтон на процесс | тонкие свойства VM пишут напрямую |
| Сессии (sessions/, ключи профилей) | `SessionController` (Core/Sessions) | SessionController; бэкапы — ContextBackupStore |
| Серверные факты (`ServerProps`) | `Main` | PromptPipeline (n_ctx, media_marker, LastPromptTokens) |
| Память (memories/, layers.json) | файлы | MemoryStore/LayerStore; surfacer только читает |

## Жизненный цикл хода

```
SendAsync (VM: ввод, вложения, user-пузырь) / heartbeat / wake / resume
  └─ Main.Turns.RunTurnAsync(continue, onEvent)   [TurnPipeline, Core]
       ├─ EnsureBudget (ContextMaintenance): /tokenize следующего промпта
        │    (+ оценка картинок: маркеры × ImageTokensMax — сервер не видит image-токены)
       │    vs окно − резерв → не влезает или запрошено ⇒ компакция
       │    (сбой → статус + SaveCurrent, ход не стартует)
       └─ [FSM Idle→Generating]
            └─ AgentLoop.RunAsync(request)   ← IAsyncEnumerable<AgentEvent>
                 рендер промпта: история + InjectedIdentity (identity+layers+trajectory)
                 + блок «Твоя сессия» (id/роль/папка; абсолютный путь после set_session_root)
                  + tool-определения + state-блок (Build + OnRendered) + мультимодальность
                 стрим токенов → onEvent → VM DispatchEvent → MessageViewModel
                 (AppendStreamChunk, троттлинг ~50 мс)
                 tool_call → ToolRegistry.ExecuteDetailedAsync (+FinalizeAsync)
                 budget-guard между итерациями → EnsureBudget → [Compacting]
                  400 «не влезает» → ContextOverflowException → принудительная компакция
                  + ровно 1 retry (только если модель ещё не ответила)
            [FSM Generating→Idle] — до флага генерации (иначе кнопки не оживут)
       итог TurnOutcome (флаги Canceled/BudgetFailed/Busy/Error + статистика хода) → VM решает, куда
       показать ошибку (пузырь или статус); отмена → CommitCanceledPartial
       рестарт в новую сборку (SelfBuildService.ConsumeRestartRequest) — в пайплайне
       SaveCurrent() — персистенция после хода
```

Сборка «следующего промпта» 1-в-1 повторяется в PromptPipeline (превью + пред-отправочный
подсчёт) — единственный источник расхождений, если менять рендер, менять оба места
(тест связки: StateBlockBuilderTests + QwenChatTemplateTests).

## Компакция (ContextMaintenance)

Бэкап сессии (без него не сжимаем) → ветка: суммаризация ранней части через submit_result;
main: слоистый конвейер L1/L2/L3 (MemoryLayerPipeline) → извлечение фактов в memories/
(best-effort). Структурные вызовы (StructuredCompletion): prefill в think-блок
(подталкивание к tool-call) + free-text fallback (текст после закрытого think-блока —
низкие кванты не вызывают submit_result). FSM: авто-вызов приходит в Generating и
возвращается туда; ручной из Idle — Idle→Compacting→Idle; запрос во время Generating
ставится флагом и исполняется гардом.

Два режима ручной компакции (2026-11): «сжать» (хвост по keepRatio остаётся дословно,
остальное — в слои) и «суммаризовать весь контекст» (вся история после system уходит
в слои L1/L2/L3, в чате остаётся только system-промпт — побег из лупа: почти новая
сессия, но с памятью). Тот же конвейер, разница только в границе; в Generating оба
режима ставятся в очередь флагом (`_requested` + `_requestedFull`). UI: кнопка-группа
«Сжать» в тулбаре (CompactCommand / CompactAllCommand).

## Инструменты

`ToolRegistry` = имя → ToolEntry (определение + исполнитель). Источники — `IToolProvider`:
- `ReflectionToolProvider(Assembly[])` — встроенные [Tool]-классы (Core + App сборки);
- динамическая регистрация `Register(entry)` — точка для MCP-клиента и плагинов.

Порядок инструментов в промпте (2026-11-12): сортировка `(Order, Name)`. `[Tool(Order = N)]`
задаётся точечно для кластеров конфузабельных инструментов (рядом — локальный контраст при
генерации имени); не задан (`int.MaxValue`) — хвост списка по алфавиту. Порядок стабилен
между ходами и не «дышит» после динамической регистрации. Парсинг аргументов строгий:
невалидное число/bool/enum — ошибка, а не тихий default (2026-12: `max_bytes='abc'` больше
не означает unbounded).

Интерактив инструментов (подтверждение shell) — pull через статический
`AgentInteraction`; оконную реализацию регистрирует `ChatInteraction` при старте.

Полки (группы инструментов) — `ShelfState` (Core/Tools, per-session shelves.json):
активация немедленная, деактивация staged (pending, снимается `FlushPending` при
естественной смене промпта — батчинг с неизбежным KV-rebuild). Единая логика у тулов
агента (`activate_shelf`/`deactivate_shelf`) и UI-меню. Доменное событие
`ShelfState.Deactivated` (группа, каталог сессии) — единственная точка, где UI
реагирует на снятие полки (например, скрытие оверлея курсора при снятии desktop);
вызывающие места не знают о реакциях.

## Память агента

- **memories/** — долговременные факты (MemoryStore, JSON на факт); классификация
  (категория/вайб/эмбеддинг) — пробами на компаньон-модели, лениво (flush на heartbeat).
- **layers.json** — слои L1 (слитые резюме) / L2 (старый L3) / L3 (свежий) — MemoryLayerStore.
- **live-recall** — MemorySurfacer подтягивает факты во время хода и между итерациями,
  всплывшее попадает в state-блок; наг менеджмента — периодическое напоминание модели.
- **trajectory.md** — «северная звезда» направления, инжектится в системный промпт.
- **diary.md** — человекочитаемый эпизод за компакцию.

Решение владельца (2026-08-25): память **общая по дизайну** — один пул воспоминаний на
процесс, полезных основному агенту; у него одного сложная схема (слои L1-L3). Скрытые
статические чтения настроек в Core/Memory — не долг, а легализация этого решения.
Возможное будущее развитие — фильтрация реколла по активному проекту/папке (сейчас агент
работает только над собой; смысл ограничивать появится, когда работа пойдёт по нескольким
местам). Не скоупить хранилища — только фильтровать выдачу.

## Формат чата: Qwen3.8 / Qwen4 (2026-12)

`ChatFormat` (Core/Templates) — дескриптор формата: единый источник правды для отличий
разметки Qwen3.8 и Qwen4 (маркеры think/tool_call, effort-инструкции, tools-секция,
`ToolResultsUseRole`, `MergeSystemContent`, `ImportantAsXml`). Ветвлений по формату в
рендере/парсере нет — всё через дескриптор. Выбор — настройка `ChatFormat`
("qwen38" дефолт / "qwen4"), фиксация на ход как у reasoningEffort.

Ключевое отличие Qwen4: llama.cpp стрипает спец-токены (think/tool_call/im_end) из
`content` строки/стрима. Поэтому клиент запрашивает `return_tokens` (output token-ids)
и восстанавливает raw через `/detokenize` (`LlmCompletionClient.GetLastRawTextAsync`,
`CompletionResult.RawText/RawTokens`); `QwenOutputParser` парсит восстановленный raw.
ServiceCompletionClient (суммаризация) — тот же путь.

Маркеры state-блока настраиваются (`StateBlockStart`/`StateBlockEnd`, дефолт
`<state>`/`</state>`) — для моделей, которые плохо реагируют на конкретный токен;
старые сообщения с каноническими тегами читаются fallback'ом. Эталонные шаблоны —
`assets/chat_template_qwen38.jinja` / `assets/chat_template_qwen40.jinja`;
эмпирическая документация формата — `docs/QWEN4_CHAT_FORMAT.md`.

## Фоновые процессы: detach + PTY (2026-11-19)

`DetachManager` (Core/Detach) — реестр откреплённых процессов сессии: лог в
`sessions/<id>/detach/<guid>.log`, персист `processes.json`, событие выхода →
state-блок (`DetachStateAnnouncer`) + wake чата, который запустил процесс (процесс
«принадлежит» чату; heartbeat-помпа недоставленных событий). UI — вкладка «Процессы»
(ProcessesViewModel): список, вывод, ввод в PTY, kill.

- `shell` с `detach=true` — запуск без stdio-пайпов (дочерний процесс не может удержать
  пайп), вывод редиректится в лог; мгновенный краш ловится поллингом; паттерн «cmd умер,
  потомок жив» — WMI-поиск живых детей. `action=list` — список detach-процессов.
  `interpreter=powershell` — через `-EncodedCommand` (кавычки/не-ASCII безопасны).
- PTY-консоль (ConPTY, `PtyProcess` + `PtyTools`): `pty_start/pty_send/pty_read/pty_stop/
  pty_list` — настоящий терминал (ReadConsole, «нажмите любую клавишу», stdin, экран).
  Полка `Console`; трекинг общий с detach.

## Самосборка (rebuild_self)

`SelfBuildService`: снапшот всего дерева в `refs/snapshots/<ts>` (временный индекс,
последние 10 — точка возврата, если новая версия сломает код) → pre-check (XAML-XML +
Roslyn-диагностика) → dotnet build прямо в run/<id>/ (ID: `yyyyMMdd-HHmmss` + 8 hex —
коллизия в одну секунду невозможна) → тест-гейт → current.txt pointer (обновляет
лаунчер) → рестарт через handshake. git-вызовы — ArgumentList (инъекция аргументов
невозможна; PushRepo с ведущим `-` отклоняется). Внешним разработчикам (opencode и т.п.)
собирать в bin/ — безопасно: работающий экземпляр живёт из run/. Journal (run/journal.json)
— источник «последней сборки» для state-блока и заголовка.

## Настройки

`AppSettings.Get()` — типизированный синглтон (паттерн NekoBot SettingsStore<T>),
файл settings.json, атомарная запись. Свойства VM — тонкие виды: чтение напрямую,
запись = мутация + INPC + дебаунс 800 мс. Новый параметр = поле AppSettings (+вид в VM).

Решение владельца (2026-08-25): плоский формат сохраняем — приложение не микросервисное,
резать на секции рано. Когда появится реальная зона со своими настройками (как «сервис
дискорда» у NekoBot) — заводится отдельный класс с `[SettingsFile("…")]`: `SettingsStore<T>`
дженерик, второй файл подключается без единой правки механизма. Профиль агента для
будущего `spawn()` собирается аддитивно, без переезда полей.

## Цели взаимодействия (типы чата)

Общение с моделью — всегда ради **цели**, и цель первична по отношению к «чату»
(урок NekoBot: ChatType). Все цели названы:

| Цель | Где живёт | Промпты |
|---|---|---|
| main-агент | сессия main, полный цикл (identity+слои+память+tools) | InjectedIdentity + блок «Твоя сессия» + state-блок |
| обычный чат | любая не-main сессия (`SessionData.Purpose="chat"`) | без инъекции |
| слои L1/L2/L3 | MemoryLayerPipeline | каталог: Merge*, Segment* |
| извлечение фактов | ContextMaintenance | каталог: MemoryExtraction* |
| субагент | профиль `subagent` в ChatProfiles | идентичность + контракт отчёта + DeniedTools |

(Цель «резюме ветки» удалена 2026-09-02: раннюю часть чата суммаризирует слоистый
конвейер, отдельного каталога суммаризации нет.)

Все сервисные промпты — в `PromptCatalog` (config/prompts.json, создаётся в рантайме),
правятся во вкладке «Настройки»; ни одной константы промпта в коде быть не должно. `SessionData.Purpose`
делает файлы сессий самоописываемыми. Профиль субагента (`subagent`) — первый
«цель-профиль» в проде: промпт + контракт результата + tools-флаг + чёрный список
тулов; `spawn_subagent` появился 2026-09-22 (см. раздел «Субагенты» ниже).
SummarizationViewModel превратится в универсальное стекло по всем целям — в будущем.

**Фундамент профилей сделан и переделан (2026-08-25, решение владельца)**: именованные
«цели» с ссылкой по ключу признаны так себе — каталог стал **статичным хранилищем профилей**
в духе настроек: `Core/Runtime/ChatProfiles.cs` (`[SettingsFile("config/chat-profiles.json")]`,
паттерн AppSettings: `ChatProfiles.Get()` доступен из любого места). Профиль = три
НЕсмешиваемых куска: **SamplerProfile** (семплер+лимиты — то, что уходит в llama.cpp),
**PromptProfile** (промпт+тулы+белый список+усилие мыслей+контракт результата),
**StateBlockProfile** (state-блок ≠ системный промпт; сегодня вкл/выкл). Запись default
гарантирована всегда (файла нет → создаётся; кусок удалён → восстановится) и пуста =
«ровно прежнее поведение» через глобальные настройки. Сессия назначает каждый кусок
СВОИМ ключом (SessionData.SamplerKey/PromptKey/StateBlockKey), null = default. UI:
шестерёнка у панели сессий → диалог назначения кусков; редактирование самих профилей —
во вкладке «Настройки» (SettingsViewModel → Profiles). main-агент ведётся идентичностью — промпт/state-куски на него
не действуют (мысль владельца: возможно, отдельный ТИП профиля для main — будущее).
Урок NekoBot учтён дважды: профиль = данные, а не класс; статика = источник правды.

## Субагенты (сделано 2026-09-22) и будущее: параллельные ходы

**Субагенты — синхронный спавн сделан** (решение владельца 2026-09-22; промпт по
паттерну opencode, 2026-09-23). MCP-наблюдаемость (2026-10-13): ошибки init/протокола —
в DiagnosticsLog + AnnouncementBoard (раньше только Debug.WriteLine — невидимо в Release). Тул `spawn_subagent` (`Core/Tools/Builtins/`): отдельный
агент с собственным контекстом и инструментами (профиль «subagent» в ChatProfiles:
идентичность + правила + контракт отчёта + `DeniedTools`: без спавна/самосборки —
без рекурсии) синхронно выполняет задачу, отчёт — как ответ тула. Пока субагент
работает, main ждёт; его окно видно владельцу (кнопка «Субагент» в тулбаре + кнопка
в пузыре tool call; `App/Views/SubagentWindowRegistry`).

**Схема слотов** (`Core/Inference/SlotAllocation` — единственный источник правды):
main=0, окна=1-2 (1 — не-main сессии главного окна, 2 — боковые окна), субагент=3
(один на всё приложение, чистится в конце хода), пробы=4 (intuition, классификация
памяти); сервисные вызовы (суммаризация/компакция) своего слота НЕ имеют — идут на
слоте суммаризируемой сессии. Пиннинг `id_slot` в `/completion` (через
`GenerationOptions.IdSlot`). При пиннинге сервер НЕ ходит в RAM prompt cache
(`update_cache=false` для явного слота, b10353) — пиннутый слот живёт в GPU
(`--no-cache-idle-slots`) и защищается **KV-якорем**: `SubagentSpawner` сохраняет
KV вызывающего в `sessions/<id>-kv.bin` (плоское имя, ~320 КБ/токен — грубая f16-оценка,
реальный размер зависит от модели) перед ходом
субагента и восстанавливает после (`KvCacheController`: /slots + save/restore/erase,
нужен `--slot-save-path`). Настройка `KvCacheEnabled` + авто-проверка места на диске;
деградация мягкая (нет места → без якоря, примечание в ответе тула).

**Слой управления (2026-11-27)**: субагенты стали «свободно плавающими» — персистентные
чаты на диске без ownership, любой чат может вести любого по sessionId. Реестр живых
субагентов (`SubagentChatRegistry`), полка `Subagents` (subagent_send / subagent_status /
subagent_read / subagent_continue / subagent_todo) и честный отчёт: если финальный ход
пуст — диагностика (упёрся в лимит генерации / незакрытый think / оборванный стрим) +
хвост reasoning вместо «(без финального сообщения)». `spawn_subagent` возвращает SessionId
и авто-активирует полку (`SubagentShelfAutoActivate`, по умолчанию true). send/continue —
без KV-якоря (пересчёт main — шум для длинных задач), гвард «один идущий за раз» (слот 3).

**Осталось (будущее)**: параллельные (background) субагенты — сейчас один на всё
приложение и синхронно; аллокатор слотов вместо фиксированной схемы; крах-восстановление
из оставленного якоря.

Триггер полного оркестратора — параллельные ходы. Две вещи спроектированы заранее;
**TurnRegistry готов (2026-08-25)**, AgentRuntime-scope начат:

**TurnRegistry** — сделан: `Core/Runtime/` (TurnState/TurnEntry/TurnRegistry) — каждый
фоновый ход получает личность: Guid, имя, состояние Queued→Running→терминал, журнал
этапов, токен отмены. Исполнитель — `BackgroundWork` поверх реестра (контракт Queue
не менялся; все сайты переведены автоматически), политика прежняя (OCE штатный путь,
прочие исключения → статус). UI — `TurnPanel` + Expander внизу MainWindow: список
(состояние цветом, имя, длительность, журнал в tooltip, отмена активных) вместо одной
статусной строки. Дочерние ходы оркестратора зарегистрируются здесь же.

**AgentRuntime-scope** — процессная статика (`AgentInteraction`, `SettingsStore<T>`,
`ChatSessions.Root`) переезжает в скоуп-объект агента: свой каталог сессий, свой маршрут
интерактива (окно у main, очередь у дочерних), свой профиль настроек. Миграция
постепенная: новые подсистемы принимают scope-параметр, старые — по касанию.
**Шаг 1 сделан (2026-08-25)**: `Core/Runtime/AgentRuntime.cs` — скоуп с провайдером
настроек и маршрутом интерактива; `AgentLoopRequest.Runtime` и `ToolContext.Runtime`
несут скоуп до цикла и инструментов (null → main); `AgentInteraction` стал фасадом над
`Main`. Цикл читает конфиг из профиля скоупа, shell тянет интерактив из
контекста. Осталось: сессии (ChatSessions.Root), скрытые статические чтения настроек
в Core/Memory, маршруты интерактива у дочерних (окно vs очередь).

Потоковая модель при этом пересматривается целиком (см. главный инвариант выше):
файловые сервисы готовы к многопоточности (AtomicFile, устойчивые List), узкие места —
UI-коллекции (маршалинг) и перечисленная статика.

## TODO-система (2026-10-14)

`TodoStore` (Core/Sessions) — `sessions/<id>/TODO.json` (LastModifiedBy agent/user, статическое событие Saved).
Инструменты: `TODO_add` (добавить задачи), `TODO_manage` (done/undone/remove по индексам).
State-блок: `todo=...` (строки списка), `todo_src=...` (кто менял).
Настройка: `TodoReminderInterval` (интервал напоминаний).

## MCP (Model Context Protocol) (2026-10-14)

`McpService` (Core/Mcp) — статический holder.
`McpClient` — JSON-RPC 2.0, stdio+http; stderr → logs/mcp/<server>.stderr.log (ротация 1 МБ).
`McpServerManager` — автопереподключение (фоновый цикл + lazy-reconnect в CallToolAsync + ReRegisterTools).
`McpToolRegistrar` — ToolEntry {server}_{tool} (коллизия с built-in → warn+skip).
Настройки: `McpServers` (List<McpServerConfig>: Name, Enabled, Transport, Command, Args, Env, Url, Description).
Инструменты: `mcp_status`, `mcp_reload` + динамические {server}_{tool}.

## QCP (Qwen Context Protocol) (2026-11-26)

`QcpService` (Core/Qcp) — статический holder; `QcpClient` — stdio-процесс с length-prefixed
кадрами (JSON envelope + BIN), capabilities-handshake, stderr-насос в logs/qcp/<module>.stderr.log;
`QcpServerManager` — lifecycle, namespaced-тулы {module}_{tool}, опциональный авто-рестарт
(`AutoRestart`, по умолчанию выключен; ручное отключение подавляет).
Бинарные рендеры tool-ответов → `<session>/artifacts/qcp/` и авто-прикрепление (`AttachmentPaths`);
события → wake в main, бинарники события → `artifacts/qcp/events/` + пути в промпте.
Ambient state — `QcpStateAnnouncer` (`qcp:<module>`). Reverse query: chat.status/focused/list.
Настройки: `QcpModules` (List<QcpServerConfig>: Name, Enabled, AutoRestart, Command, Args, Env,
Description, ChatGuid). Полка `qcp` + таблица «QCP Modules»; инструменты `qcp_status`, `qcp_reload`,
`qcp_disconnect` (остановить модуль перед ребилдом; подавляет авто-рестарт).
Первый потребитель — Sandbox3D (`qcp/modules/sandbox3d/src/Sandbox3D.Qcp`). Спека — qcp/docs/QCP.md,
гайд модуля — qcp/docs/QCP-MODULE.md, лог разработки — qcp/docs/DEVLOG.md.

## Intuition (логит-пробы) (2026-10-14)

`IntuitionTools` (Core/Tools/Builtins) — 3 инструмента: `intuition_choice`, `intuition_rating`, `intuition_vibe`.
Слот 4 (SlotAllocation.Probe).
Настройки: `IntuitionFormat` (по умолчанию "lines"), `IntuitionDebugDump` (по умолчанию false).
Для чего: быстрая проверка интуиции / второй выбор среди вариантов без траты полного хода.

## Pigeon (мессенджер для Qwen'ов) (2026-10-15/16)

`PigeonSession` (Core/Pigeon) — резидентный клиент pigeon-сервера, состояние **per-session** (`sessions/<id>/pigeon.json`); long-poll новых сообщений, mention будит heartbeat **этого** окна (Register по SessionId). Авто-подключение при старте: `PigeonEndpoint` + наличие pigeon.json. Активация полки `pigeon` при connect. Тулы (App/Tools/PigeonTools): `pigeon_connect`, `pigeon_disconnect`, `pigeon_read`, `pigeon_send`, `pigeon_who`, `pigeon_channels`, `pigeon_status`. Диалог 🕊 в тулбаре чата (`PigeonDialog`). Сервер и клиент — `tools/pigeon` (Pigeon.Server: HTTP API + веб-UI; Pigeon.Client). Спецификация — docs/MESSANGER.md. State-анонсер `PigeonStateAnnouncer` даёт строку `pigeon:` в state-блоке.

## Почта (Mail) (2026-10-29)

`MailService` (Core/Mail) — IMAP/SMTP-клиент на MailKit 4.x (процессный, одно соединение на
процесс). `MailMonitor` (Core/Mail) — poll-цикл на UI-контексте (инвариант: агентный код на
UI-потоке, как PigeonSession.PollLoopAsync): каждые N секунд (PollIntervalSeconds, мин 10)
проверяет непрочитанные в INBOX, обновляет состояние для state-строки, будит main-окно по
политике WakePolicy (если чат idle). Wake — один раз на батч (не спамит на каждое письмо).

Настройки: `MailSettings` (Core/Mail) — `[SettingsFile("config/mail.json")]` (отдельный файл,
секреты — в .gitignore): Enabled, ImapHost/Port, SmtpHost/Port, WakePolicy (All/Folders/Senders),
WakeSenders, PollIntervalSeconds, OAuthClientId/Secret, RefreshToken, Email, Password.
`MailSettings.Configured` = Enabled + (RefreshToken или Password) — единый источник правды.

OAuth2 (Google): PLAIN (пароль) блокируется; путь — OAuth2 desktop flow. `mail_auth` (App/Tools)
открывает системный браузер, принимает authorization code на loopback redirect 127.0.0.1 со
случайным портом, проверяет state и обменивает код на refresh token с PKCE (S256). Ручное
копирование кода не нужно. Refresh token сохраняется в config/mail.json; Enabled включается
только после успешного обмена. Access token — из refresh token, кэш на 50 мин
(MailService.GetAccessTokenAsync). PLAIN — для не-Google провайдеров (Password в settings).

State-блок: `MailStateAnnouncer` (Core/Mail, IStateAnnouncer, метка "mail") — строка
«inbox N unread (latest HH:MM: "subject" from …)». Регистрация — в Main.WireRuntimeCore
(список анонсеров StateBlockBuilder), как PigeonStateAnnouncer.

Wake: `MailMonitor.RegisterMain` (Main.RegisterSession) — main-окно единственный wake-приёмник
(почта процессный ресурс, не per-session; state-строка видна всем сессиям). Side-окна не будим.

Полка `mail` (ToolGroup.Mail = 7): тулы (App/Tools/MailTools.cs): mail_check (непрочитанные),
mail_read (полное письмо + mark seen), mail_send, mail_reply, mail_move (архив/спам),
mail_download_attachment (в sessions/<id>/artifacts/mail/). `mail_auth` (App/Tools/MailAuthTool.cs)
— OAuth2 setup. Тулы работают через `MailHolder.GetOrConnectAsync` (ленивое подключение).

Auto-start: MainViewModel ctor — если MailSettings.Configured → MailMonitor.TryStart()
(poll-цикл на UI-контексте). Shutdown: AppLifecycle "mail" → MailMonitor.Stop().

UI: MailSettingsView (App/Views) — секция в Настройках (Expander "Почта"): тумблер, IMAP/SMTP
host/port, poll interval, wake policy + senders, OAuth client id/secret + email. Code-behind
работает с MailSettings напрямую (паттерн McpSettingsView).

## Desktop tools (2026-10-14)

`DesktopTools` (App/Desktop) — 10 инструментов: desktop_screenshot, desktop_grid_screenshot, desktop_click, desktop_move, desktop_type, desktop_key, desktop_scroll, desktop_drag, list_windows, focus_window.
Win32 P/Invoke, оверлей-курсор DesktopCursorOverlay.
Настройка: `DesktopCursorOverlay` (по умолчанию true).

## Browser tools (2026-10-14)

`BrowserTools` (App/Browser) — 22 инструмента (WebView2, CDP, 1280x800 viewport):
browser_diagnose, browser_navigate, browser_click, browser_click_at, browser_cursor_move, browser_type, browser_key, browser_select, browser_scroll, browser_hover, browser_wait, browser_screenshot, browser_screenshot_full, browser_screenshot_series, browser_extract, browser_find, browser_download, browser_upload, browser_fetch, browser_evaluate, browser_console, browser_network.

## CSharp tools (2026-10-14)

`CSharp*Tool` (Core/Roslyn) — 11 инструментов: csharp_callers, csharp_class_map, csharp_definition, csharp_diagnostics, csharp_move_type, csharp_outline, csharp_reference_report, csharp_references, csharp_rename, csharp_symbol, csharp_unused_usings.

## Memory tools (2026-10-14)

`Memory*Tool` (Core/Tools/Builtins) — 6 инструментов: memory_add, memory_get, memory_list, memory_delete, memory_merge, memory_manage.
MemoryToolGate — скрытие memory_* при MemoryEnabled=false.

## File tools (2026-10-14)

`*FileTool` (Core/Tools/Builtins) — 10 инструментов: read_file, write_file, edit_file, glob, grep, attach_image, load_image, remove_attachments, message_edit_content, set_session_root.
Дополнительно: webfetch (получение контента веб-страниц), sleep (ожидание).

## App tools (2026-10-14)

`*Tool` (App/Tools) — 6 инструментов: screenshot, switch_tab, app_window, sanity_check, activate_shelf, deactivate_shelf.
Дополнительно: get_settings, set_setting (чтение/запись настроек).

## Самосборка лаунчера (2026-10-14)

`RebuildLauncherTool` (Core/SelfBuild) — пересборка GUI-лаунчера и watchdog.
Проверка: GUI-лаунчер должен быть закрыт (иначе бинарник заблокирован).
Сборка: dotnet build → launcher/.
После пересборки владелец должен перезапустить лаунчер.

**QwenRig (2026-12)** — панель в лаунчере (`RigService`): standalone-сервис воркеров
(порт 8199) с запуском/остановкой и health-проверкой; `RigAutoStart` — поднять rig при
открытии лаунчера, если харнесс не запущен. При старте харнесса standalone-rig
останавливается (MCP-инстанс харнесса owns rig; порт и sessions/ не могут обслуживать
два процесса).

## Настройки (2026-10-14)

Полный список — в `src/QwenPlayground.Core/Settings/SettingsStore.cs` (AppSettings):
- MemoryEnabled, Endpoint, PigeonEndpoint, MaxTokens, ContextSize, ProjectRoot, AdditionalWorkspaces
- ReasoningEffort, ChatFormat (qwen38/qwen4), StateBlockStart, StateBlockEnd, HeartbeatEnabled, HeartbeatIntervalMinutes, CompactKeepRatio, ImageTokensMax
- CompanionEndpoint, CompanionEnabled, Temperature, TopP, TopK, MinP, RepeatPenalty, Seed
- MaxIterations, SanityCheckInterval, IntuitionFormat, IntuitionDebugDump
- PushOnRebuild, PushRepo, LastSessionId, KvCacheEnabled, SaveGenerationPrompts, TrafficLogEnabled
- YoloMode, FocusOnConfirmation, MemoryFlushBudget, MemoryScanProbeBudget, MemorySurfacingThreshold
- MemoryLiveRecallMinTokens, MemoryLiveRecallIntervalSec, MemoryNagEnabled, MemoryNagIntervalRenders
- RecallTopX, RecallMinScore, SimilaritySimilarMin, SimilarityDistinctMax, SimilarityConfidentMaxEntropy
- MemoryDialogueBudgetTokens, MemoryDialogueMaxMessages, MemoryClassifyNProbs, MemoryClassifyNPredict
- MemoryRerankNProbs, MemoryRerankNPredict, MemoryRerankMaxCandidates, MemoryRerankCandidateContentLength
- MemoryCategoryWeight, MemoryEmojiWeight, MemoryMaxFactsPerCompaction, MemoryDiaryMaxEntryLength
- DesktopCursorOverlay, DiagnosticsMode, DraftSaveIntervalSeconds, TodoReminderInterval, McpServers, QcpModules
- SubagentShelfAutoActivate (авто-активация полки Subagents при спавне субагента)

## Осознанные жертвы расширяемости

Полный список с причинами — в refactoring.md («Роль MainViewModel и жертвы…»). Кратко:
генерационный switch в VM (до оркестратора), главный поток как инвариант, процессная
статика (с 2026-08-25 это фасады над `AgentRuntime.Main` — маршрутизация через
`Runtime`-параметры уже возможна), фиксированные сборки тулов (шов Register уже есть).
