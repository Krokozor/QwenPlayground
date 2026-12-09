using System.Reflection;
using QwenPlayground.Core.Agent;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Compaction;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.Heartbeat;
using QwenPlayground.Core.Inference;
using QwenPlayground.Core.Memory;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.Pigeon;
using QwenPlayground.Core.Runtime;
using QwenPlayground.Core.Sessions;
using QwenPlayground.Core.Settings;
using QwenPlayground.Core.Subagents;
using QwenPlayground.Core.Templates;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.Main;

/// <summary>
/// Хуки в оболочку (UI): фасад не знает про WPF — статус-строка, флаг генерации,
/// окошко ввода (драфт), heartbeat-ход (пузырь + генерация), flush памяти,
/// меню полок, shutdown процесса.
/// </summary>
public sealed record UiHooks(
    Action<string> Status,
    Action<bool> Generating,
    Func<string> DraftInput,
    Action<string> DraftInputSet,
    Action SaveCurrent,
    Func<string, Task> HeartbeatStartTurn,
    Func<Task> FlushMemory,
    Action OnCompactedUi,
    Action ShutdownApp,
    /// <summary>
    /// «Отправить при следующей возможности»: провайдер queued-сообщения. Агентный цикл
    /// вызывает его в начале каждой итерации (со 2-й) — если пользователь вооружил очередь
    /// во время хода, возвращается user-сообщение, которое вставляется в разговор ПЕРЕД
    /// следующим вызовом модели (после инструментов текущей итерации). Провайдер сам
    /// снимает вооружение и очищает ввод. null — очереди нет (или контекст без UI).
    /// </summary>
    Func<ChatMessage?>? QueuedMessage);

/// <summary>
/// Композиционный корень main-агента (паттерн NekoBot): владеет всем графом
/// сервисов и знает порядок их сборки. UI (MainViewModel) — протокол-адаптер:
/// пузыри, команды, тонкие виды настроек; качает UI-таймеры, регистрирует
/// UI-сервисы жизненного цикла и вызывает Lifecycle.StartAll.
///
/// Конструктор ничего не стартует (StartAll — за UI, после регистрации
/// UI-сервисов) и не загружает сессии — за адаптером (вид должен быть готов).
/// </summary>
public sealed class Main
{
    /// <summary>
    /// Единственный экземпляр на процесс (ставится в конструкторе). Точка доступа для
    /// инструментов, у которых в руках только ToolContext (spawn_subagent): композиционный
    /// корень один, скоупы агентов через него.
    /// </summary>
    public static Main? Instance { get; private set; }

    private readonly InjectedIdentity _identity = new();
    private readonly ExternalToolsNote _externalTools = new();

    // ── Общие сервисы (на всё приложение) ───────────────────────────────────────────
    public ToolRegistry Tools { get; }
    public ServerProps ServerProps { get; } = new();
    public PairsStore PairsStore { get; }

    /// <summary>
    /// Слои памяти main-сессии (sessions/main/layers.json) — ОДИН писатель
    /// (фаза 3, план 2026-09-28): ContextMaintenance (компакция) и вкладка
    /// «Суммаризация» пишут через этот экземпляр, а не через собственные new.
    /// </summary>
    public MemoryLayerStore LayerStore { get; } = new();

    /// <summary>Хранилище фактов памяти — общий экземпляр (VM не конструируют свои new).</summary>
    public MemoryStore Memory { get; } = new();
    public BackgroundWork Background { get; }
    public ServiceCompletionClient ServiceLlm { get; }
    public AppLifecycle Lifecycle { get; }
    public SessionController Sessions { get; }

    // ── Субагенты (KV-якорь + оркестрация спавна) ────────────────────────────────────
    /// <summary>Ручное управление KV-кешем сервера: /slots, save/restore/erase (см. KvCacheController).</summary>
    public KvCacheController KvCache { get; } = new();
    /// <summary>Оркестратор спавна субагентов: KV-якорь main'а + исполнитель (регистрация в UI, App).</summary>
    public SubagentSpawner Subagents { get; }

    /// <summary>
    /// Хук «запрошен перезапуск» (rebuild_self): App регистрирует выход приложения.
    /// Без него ход продолжает работать после RequestRestart — UI-поток занят, graceful-kill
    /// watchdog'а виснет, и живут ДВА процесса (инцидент 2026-09-23).
    /// </summary>
    public Action? RestartRequested;

    // ── Рантайм main-агента (пер-разговорные сервисы; форварды для совместимости) ──
    public ChatRuntime Runtime { get; }
    public ChatLog Log => Runtime.Log;
    public ChatStateMachine ChatState => Runtime.ChatState;
    public CompactionPreview Compaction => Runtime.Compaction;
    public MemorySurfacer MemorySurfacer => Runtime.MemorySurfacer;
    public SystemPromptAssembler PromptAssembler => Runtime.PromptAssembler;
    public StateBlockBuilder StateBlocks => Runtime.StateBlocks;
    public PromptPipeline Pipeline => Runtime.Pipeline;
    public ContextMaintenance Maintenance => Runtime.Maintenance;
    public DraftKeeper Draft => Runtime.Draft;
    public TurnPipeline Turns => Runtime.Turns;
    public int EffectiveContextSize => Runtime.EffectiveContextSize;

    public Main(UiHooks hooks, params Assembly[] toolAssemblies)
    {
        Instance = this;
        // ── Общие сервисы (на всё приложение) ────────────────────────────────────────
        Tools = new ToolRegistry(toolAssemblies);
        // Дефолтная рабочая папка (настройка ProjectRoot): создаём на старте, чтобы
        // path-тулы работали из коробки. Автосоздание на каждый ход убрано 2026-10-01:
        // ход и тулы папки не создают (валидация — только существование).
        var defaultRoot = AppSettings.Get().ProjectRoot;
        if (!string.IsNullOrWhiteSpace(defaultRoot))
        {
            try
            {
                Directory.CreateDirectory(defaultRoot);
            }
            catch
            {
                // Старт не роняем: папка может появиться позже, path-тулы скажут об ошибке.
            }
        }
        // Субагенты: KV-якорь вокруг синхронного хода (якорь — слот main, файл — в sessions/).
        // Runner (окно + ход) регистрирует UI (App) после старта.
        Subagents = new SubagentSpawner(KvCache, () => Sessions!.CurrentId);
        PairsStore = new PairsStore(Memory.Root);
        Background = new BackgroundWork(hooks.Status);
        // Сервисные LLM-вызовы (суммаризация/компакция/конвейер/память): эндпоинт и
        // семплер вычисляются на каждый вызов из живых настроек.
        ServiceLlm = new ServiceCompletionClient(
            () => AppSettings.Get().Endpoint,
            () => AppSettings.Get().ToGenerationOptions(ServiceCompletionClient.MaxTokens));
        // Жизненный цикл: единая точка старта/остановки сервисов (закрытие — LIFO, без бросков).
        Lifecycle = new AppLifecycle(hooks.Status);

        // ── Рантайм main-агента: пер-разговорные сервисы (бандл — ChatRuntime) ──────
        // Сессия динамична: селектор главного окна переключает сессии, хуки ссылаются
        // на Sessions лениво (заполняется ниже; ! — присвоение гарантированно до вызова
        // лямбд, компилятор через порядок конструктора не видит).
        Runtime = new ChatRuntime(() => Sessions!.CurrentId, ServerProps);
        var rt = Runtime;
        // Скоуп main-агента — статичный (провайдер настроек и интерактив зарегистрированы
        // на нём исторически: AgentInteraction → Main.Confirm, UI — через ChatInteraction).
        rt.Scope = AgentRuntime.Main;
        WireRuntimeCore(rt, new RuntimeWiring(
            hooks,
            SessionDirectory: () => Sessions!.DirectoryFor(Sessions.CurrentId),
            PromptKey: () => Sessions!.PromptKey,
            Root: () => SessionRoots.Resolve(Sessions!.Root, AppSettings.Get().ProjectRoot),
            SlotId: () => Sessions!.CurrentSlotId,
            _identity,
            _externalTools,
            LayerStore,
            // Внешний канал wake/ файлов — только main (файлы адресованы main-агенту);
            // страж процесса — process-level, тоже только main.
            WakeSignals: new WakeSignalStore(),
            WatchdogGuard: WatchdogLauncher.EnsureAlive));
        // Сессии: после драфта (WireRuntimeCore создаёт Draft последним — Load пользуется драфтом).
        Sessions = new SessionController(rt.Log, rt.Draft, rt.MemorySurfacer);
        // Ход: после сессий (пользуется их ключами/каталогом) и maintenance (бюджет-гард).
        // Слот — свойство ТЕКУЩЕЙ сессии (SessionData.SlotId, выбор в UI): каждая сессия
        // на своём слоте → переключение без вытеснения чужих KV-кэшей. Дефолты схемы:
        // main → 0, не-main → 1; KV-якорь субагентов адресует слот вызывающего
        // (ToolContext.SlotId) — динамически, как есть.
        WireTurns(rt, hooks, new TurnSessionView(
            () => Sessions.CurrentId,
            () => Sessions.DirectoryFor(Sessions.CurrentId),
            () => Sessions.SamplerKey,
            () => Sessions.PromptKey,
            () => Sessions.StateBlockKey,
            Sessions.SaveCurrent,
            () => Sessions.CurrentSlotId,
            () => Sessions.Root,
            Sessions.SetRoot));
        // ── Main-специфичное ─────────────────────────────────────────────────────────
        // Heartbeat — per-chat (в WireRuntimeCore → rt.Heartbeat): настраиваемое
        // расписание и внешние будильщики разделены (решение владельца, 2026-10-16);
        // тик (20 с) качает UI-таймер окна (ChatViewModel).
        // Pigeon (docs/MESSANGER.md): процессные зависимости клея — self-report модели
        // (активный /props, кэш ServerProps: карточка не уходит с "unknown").
        // PER-SESSION зависимости (busy + wake) — в RegisterSession ниже и в
        // CreatePinnedRuntime: mention будит heartbeat СОБСТВЕННОГО окна сессии,
        // не main (решение владельца, 2026-10-16).
        PigeonSession.WireDeps(
            async ct =>
            {
                await ServerProps.FetchAsync(AppSettings.Get().Endpoint, ct);
                return ServerProps.Name;
            });
        // Main-сессия динамическая (селектор) — перерегистрируем при каждом переключении.
        Sessions.SessionChanged += () => RegisterSession(rt);
        RegisterSession(rt);
    }

    /// <summary>
    /// Рантайм, закреплённый за сессией (окно субагента, мультиоконный квест, стадия C):
    /// общие сервисы (Tools/ServerProps/ServiceLlm) шарятся с приложением, сессия фиксирована
    /// — селектор главного окна на неё не влияет. Ключи профилей — из параметров (null = default);
    /// хуки — UI окна. Идентичность main-агента не участвует (не-main сессия — профиль-промпт).
    /// </summary>
    public ChatRuntime CreatePinnedRuntime(string sessionId, UiHooks hooks,
        string? samplerKey = null, string? promptKey = null, string? stateBlockKey = null,
        int slotId = SlotAllocation.SideWindow)
    {
        var rt = new ChatRuntime(() => sessionId, ServerProps) {
            SamplerKey = samplerKey,
            PromptKey = promptKey,
            StateBlockKey = stateBlockKey
        };
        // Собственный скоуп: интерактив (карточка подтверждения) регистрирует хост окна
        // (ChatWindow.CreatePinnedChat), профиль настроек пока — общий синглтон
        // (per-scope профили — фаза 4/оркестратор).
        rt.Scope = new AgentRuntime();
        // Счётчик id — на каждое сообщение в сайдкар (как у main-логa): pinned-сессия
        // (субагент) тоже может не дожить до SavePinned (hard-kill при rebuild).
        rt.Log.Added += _ => Sessions.TouchCounter(sessionId, rt.Log.NextMessageId);
        // Рабочая папка pinned-сессии (план 2026-10-01): живёт в замыкании рантайма
        // (сессия закреплена — контроллер главного окна её не ведёт). Стартовое значение
        // — из файла сессии (reopening), у новой (субагент) файла ещё нет → дефолт:
        // папка проекта (2026-10-05, как и новые сессии главного окна).
        var pinnedRoot = Sessions.LoadData(sessionId)?.Root
            ?? SessionRoots.DefaultForNew(AppSettings.Get().ProjectRoot);
        string? SetPinnedRoot(string path)
        {
            var error = SessionController.ValidateRoot(path, out var full);
            if (error is not null)
            {
                return error;
            }
            pinnedRoot = full;
            Sessions.SavePinned(sessionId, rt.Log, samplerKey, promptKey, stateBlockKey, root: pinnedRoot);
            return null;
        }
        // Пinned-рантайм: свои identity/layer-store (изоляция от main-агента),
        // каталог и ключи — фиксированные (сессию не переключают). Слот — закреплён
        // (SlotAllocation): субагент → 3, ручное окно → 2 (дефолт; 1 — дефолт не-main).
        // Слои pinned-сессии — в ЕЁ каталоге (фаза 3, план 2026-09-28): дефолтный
        // конструктор MemoryLayerStore = sessions/main, и компакция субагента
        // перезаписывала layers.json ГЛАВНОЙ сессии.
        WireRuntimeCore(rt, new RuntimeWiring(
            hooks,
            SessionDirectory: () => Sessions.DirectoryFor(sessionId),
            PromptKey: () => promptKey,
            Root: () => SessionRoots.Resolve(pinnedRoot, AppSettings.Get().ProjectRoot),
            SlotId: () => slotId,
            new InjectedIdentity(),
            new ExternalToolsNote(),
            new MemoryLayerStore(Sessions.DirectoryFor(sessionId)),
            // Пinned-окно: ни wake/ файлов (канал main-агента), ни стража процесса.
            WakeSignals: null,
            WatchdogGuard: null));
        WireTurns(rt, hooks, new TurnSessionView(
            rt.SessionId,
            () => Sessions.DirectoryFor(sessionId),
            () => samplerKey,
            () => promptKey,
            () => stateBlockKey,
            () => Sessions.SavePinned(sessionId, rt.Log, samplerKey, promptKey, stateBlockKey, root: pinnedRoot),
            () => slotId,
            () => pinnedRoot,
            SetPinnedRoot));
        // Pigeon: свои busy + wake (mention будит ЭТО окно, не main). Внешний wake —
        // в per-chat контроллер (rt.Heartbeat.Wake): сразу, без ожидания тика,
        // независимо от HeartbeatEnabled; присмотр хода — внутри контроллера.
        PigeonSession.Register(
            Sessions.DirectoryFor(sessionId),
            () => rt.ChatState.IsBusy,
            reason => rt.Heartbeat!.Wake(reason));
        // Detach (решение владельца, 2026-11-19: процесс принадлежит чату, который его
        // запустил): события выхода будят heartbeat ЭТОГО окна (паттерн pigeon).
        QwenPlayground.Core.Detach.DetachManager.Register(
            Sessions.DirectoryFor(sessionId),
            () => rt.ChatState.IsBusy,
            reason => rt.Heartbeat!.Wake(reason));
        return rt;
    }

    /// <summary>
    /// Pigeon per-session зависимости (решение владельца, 2026-10-16: mention будит
    /// СОБСТВЕННОЕ окно сессии, не main): каталог сессии рантайма → (busy её ChatState,
    /// wake — в WakeSignalStore ЕЁ окна). Main-рантайм: каталог динамический (селектор
    /// переключает сессии) — RegisterSession вызывается на старте и при каждом
    /// переключении (Sessions.SessionChanged).
    /// </summary>
    /// <summary>Каталог сессии, зарегистрированный в pigeon для main-окна (Unregister при переключении).</summary>
    private string? _pigeonRegisteredDir;

    /// <summary>Каталог сессии, зарегистрированный в detach для main-окна (Unregister при переключении).</summary>
    private string? _detachRegisteredDir;

    private void RegisterSession(ChatRuntime rt)
    {
        var dir = Sessions.DirectoryFor(rt.SessionId());
        // Переключение main-сессии: устаревшая запись не должна будить main-окно от имени
        // чужой сессии (mention без окна ждёт в state-строке, не просыпает чужой чат).
        if (_pigeonRegisteredDir is { } old && !string.Equals(old, dir, StringComparison.OrdinalIgnoreCase))
        {
            PigeonSession.Unregister(old);
        }
        _pigeonRegisteredDir = dir;
        // Внешний wake: сразу, без ожидания тика, независимо от HeartbeatEnabled.
        PigeonSession.Register(dir, () => rt.ChatState.IsBusy, reason => rt.Heartbeat!.Wake(reason));
        // Detach: main-окно перерегистрируется при переключении сессии (как pigeon) —
        // события уехавшей сессии ждут без окна, а не будят main от имени чужой сессии.
        if (_detachRegisteredDir is { } oldDetach && !string.Equals(oldDetach, dir, StringComparison.OrdinalIgnoreCase))
        {
            QwenPlayground.Core.Detach.DetachManager.Unregister(oldDetach);
        }
        _detachRegisteredDir = dir;
        QwenPlayground.Core.Detach.DetachManager.Register(dir, () => rt.ChatState.IsBusy, reason => rt.Heartbeat!.Wake(reason));
        // Почта: main-окно — единственный wake-приёмник (почта процессный ресурс, не per-session).
        QwenPlayground.Core.Mail.MailMonitor.RegisterMain(
            () => rt.ChatState.IsBusy,
            reason => rt.Heartbeat!.Wake(reason));
        // QCP (docs/QCP.md): main-окно — wake-приёмник событий модулей (MVP; per-chat по
        // chat GUID — future). Как почта: процессный ресурс, не per-session.
        QwenPlayground.Core.Qcp.QcpService.RegisterMain(
            () => rt.ChatState.IsBusy,
            reason => rt.Heartbeat!.Wake(reason),
            () => Sessions.DirectoryFor(rt.SessionId()));
        // QCP reverse query (docs/QCP.md §12): модуль спрашивает состояние harness'а
        // (chat.status/focused/list) — информационная связанность, read-only.
        QwenPlayground.Core.Qcp.QcpService.RegisterQueryHandler(
            (name, payload) => HandleQcpQueryAsync(name, rt));
    }

    /// <summary>
    /// Reverse query (docs/QCP.md §12): модуль → harness. Отвечает read-only состоянием
    /// main-чата: chat.status (busy), chat.focused (sessionId), chat.list. Неизвестный
    /// name — error (модуль не виснет).
    /// </summary>
    private static Task<System.Text.Json.Nodes.JsonNode?> HandleQcpQueryAsync(
        string name, ChatRuntime rt)
    {
        var busy = rt.ChatState.IsBusy;
        var sessionId = rt.SessionId();
        System.Text.Json.Nodes.JsonNode? result;
        switch (name)
        {
            case "chat.status":
                result = new System.Text.Json.Nodes.JsonObject { ["busy"] = busy };
                break;
            case "chat.focused":
                result = new System.Text.Json.Nodes.JsonObject { ["sessionId"] = sessionId, ["busy"] = busy };
                break;
            case "chat.list":
                result = new System.Text.Json.Nodes.JsonArray
                {
                    new System.Text.Json.Nodes.JsonObject { ["sessionId"] = sessionId, ["busy"] = busy, ["role"] = "main" }
                };
                break;
            default:
                result = new System.Text.Json.Nodes.JsonObject { ["error"] = $"unknown query '{name}'" };
                break;
        }
        return Task.FromResult<System.Text.Json.Nodes.JsonNode?>(result);
    }

    /// <summary>
    /// Различия рантаймов в общей проводке: хуки (UI окна), источники каталога сессии
    /// и профильного ключа (main — динамические, pinned — фиксированные), идентичность
    /// и слой-стор памяти (main — общие поля, pinned — собственные).
    /// </summary>
    private sealed record RuntimeWiring(
        UiHooks Hooks,
        Func<string> SessionDirectory,
        Func<string?> PromptKey,
        /// <summary>
        /// Разрешённая рабочая папка сессии (план 2026-10-01): своя у сессии или
        /// глобальный дефолт из настроек; null — нигде. Живое значение (root может
        /// смениться в ходе сессии — set_session_root).
        /// </summary>
        Func<string?> Root,
        /// <summary>Слот сессии (SlotAllocation): компакция/суммаризация идут на слоте самой сессии.</summary>
        Func<int?> SlotId,
        InjectedIdentity Identity,
        ExternalToolsNote ExternalTools,
        MemoryLayerStore LayerStore,
        /// <summary>
        /// Внешний канал wake/ файлов (решение владельца, 2026-10-16: настраиваемое
        /// расписание и внешние будильщики разделены): main — файл-хранилище, pinned — null.
        /// </summary>
        WakeSignalStore? WakeSignals,
        /// <summary>Страж процесса (process-level, main только): живость watchdog'а на каждом тике.</summary>
        Action? WatchdogGuard);

    /// <summary>
    /// Общие пер-разговорные сервисы — идентичны для main- и pinned-рантаймов:
    /// Assembler → StateBlocks → Pipeline → Maintenance → Draft. Порядок важен:
    /// Draft создаётся последним, ДО сессий (SessionController.Load пользуется драфтом).
    /// </summary>
    private void WireRuntimeCore(ChatRuntime rt, RuntimeWiring w)
    {
        rt.PromptAssembler = new SystemPromptAssembler(
            rt.SessionId,
            w.PromptKey,
            w.SessionDirectory,
            w.Root,
            w.Identity,
            w.ExternalTools,
            Tools);
        // TODO-напоминатель: Peek чистый (в StateBlocks, превью не двигает счётчик),
        // OnRendered — в Turns после реального рендера. Каталог — текущей сессии
        // (main — динамический, pinned — фиксированный); интервал — из живых настроек.
        rt.Todo = new TodoReminder(
            w.SessionDirectory,
            () => AppSettings.Get().TodoReminderInterval);
        // Heartbeat — per-chat (решение владельца, 2026-10-16: доступен для всех чатов
        // процесса; настраиваемое расписание и внешние будильщики разделены): тик 20 с
        // качает UI-таймер окна (ChatViewModel), Wake/WakeNow — внешние события.
        rt.Heartbeat = new HeartbeatController(
            w.WakeSignals,
            isBusy: () => rt.ChatState.IsBusy,
            heartbeatEnabled: () => AppSettings.Get().HeartbeatEnabled,
            heartbeatIntervalMinutes: () => AppSettings.Get().HeartbeatIntervalMinutes,
            setStatus: w.Hooks.Status,
            startTurn: w.Hooks.HeartbeatStartTurn,
            flushMemory: w.Hooks.FlushMemory,
            background: Background,
            watchdogGuard: w.WatchdogGuard);
        // Доска сообщений state-блока: pull-анонсеры (состояние на момент рендера) +
        // BoardAnnouncer — дрейн статичной мусорки (push из кода без интерфейса).
        // csharp-строка state-блока (фаза 2, 2026-11-05): только при активной полке,
        // каждые 10 рендеров или при изменении трека. Peek — в билдере (чистый),
        // OnRendered — в Turns (после реального рендера).
        rt.CSharpState = new CSharpStateLine(
            w.SessionDirectory,
            w.Root,
            () => rt.PromptAssembler.EffectiveShelves().Any(s => s == QwenPlayground.Core.Chat.ToolGroup.CSharp));
        rt.StateBlocks = new StateBlockBuilder(
            rt.Log.AssignPendingIds,
            () => rt.Log.NextMessageId,
            () => rt.EffectiveContextSize,
            ServerProps,
            () => rt.Log,
            () => rt.MemorySurfacer.GetSurfacedForStateBlock(),
            [rt.MemorySurfacer, new PigeonStateAnnouncer(w.SessionDirectory), new QwenPlayground.Core.Detach.DetachStateAnnouncer(w.SessionDirectory), new QwenPlayground.Core.Mail.MailStateAnnouncer(), new QwenPlayground.Core.Qcp.QcpStateAnnouncer(), new BoardAnnouncer()],
            () => PairsStore.Pending,
            () => rt.Todo.Peek(),
            () => rt.CSharpState?.Peek());
        rt.Pipeline = new PromptPipeline(
            () => rt.Log,
            () => rt.PromptAssembler.ResolveSystemPrompt(),
            Tools,
            ServerProps,
            messages => rt.StateBlocks.Build(),
            ct => MultimodalContext.BuildAsync(w.SessionDirectory(), AppSettings.Get().Endpoint, ServerProps, ct),
            activeShelves: () => rt.PromptAssembler.EffectiveShelves(),
            // Профильный список (фаза 2, план 2026-09-28): тот же ToolsFor, что ход —
            // превью, бюджет-подсчёт и запрос совпадают (исправлен пересчёт субагента).
            advertisedTools: () =>
            {
                var profile = ChatProfiles.Get().ResolvePrompt(w.PromptKey());
                return rt.PromptAssembler.ToolsFor(profile.AllowedTools, profile.DeniedTools);
            },
            // Мелкая починка (пункт A): для подсчёта токенов — непотребляющий state-рендер.
            stateBlockPure: messages => rt.StateBlocks.Build(consume: false));
        rt.Maintenance = new ContextMaintenance(
            rt.Log,
            rt.ChatState,
            rt.Compaction,
            // Суммаризация — на слоте сессии, которую сжимаем: контекст сессии после сжатия
            // меняется в любом случае, а отдельный сервисный слот раздувал бы KV-пул.
            (user, system, onChunk, ct) => ServiceLlm.CompleteStructuredAsync(user, system, onChunk, ct, w.SlotId()),
            w.LayerStore,
            rt.MemorySurfacer,
            ct => rt.Pipeline.CountNextTokensAsync(ct),
            async () =>
            {
                // Реальный n_ctx сервера (кэш), иначе настроенный ContextSize.
                await ServerProps.FetchAsync(AppSettings.Get().Endpoint);
                return rt.EffectiveContextSize;
            },
            rt.SessionId,
            new ContextBackupStore(ChatSessions.Root),
            new ContextMaintenance.Ui(w.Hooks.Status, w.Hooks.Generating, w.Hooks.SaveCurrent),
            onCompacted: () =>
            {
                rt.PromptAssembler.DeactivateUnusedShelves(rt.Log);
                w.Hooks.OnCompactedUi();
            });
        // Драфт окошка ввода.
        rt.Draft = new DraftKeeper(
            w.Hooks.DraftInput,
            w.Hooks.DraftInputSet,
            rt.SessionId,
            new SessionDraftStore(ChatSessions.Root),
            () => AppSettings.Get().DraftSaveIntervalSeconds);
    }

    /// <summary>
    /// Пайплайн хода — последний в цепи: нужен сессионный вид (main — динамический,
    /// pinned — фиксированный) и (для main) уже созданный SessionController.
    /// </summary>
    private void WireTurns(ChatRuntime rt, UiHooks hooks, TurnSessionView sessionView)
    {
        rt.Root = sessionView.Root;
        rt.Turns = new TurnPipeline(
            rt.Log,
            rt.ChatState,
            Tools,
            rt.StateBlocks,
            rt.Maintenance,
            ServerProps,
            sessionView,
            rt.PromptAssembler,
            rt.MemorySurfacer,
            hooks.Status,
            hooks.Generating,
            hooks.ShutdownApp,
            todo: rt.Todo,
            scope: rt.Scope,
            queuedMessage: hooks.QueuedMessage,
            csharpState: rt.CSharpState);
    }
}
