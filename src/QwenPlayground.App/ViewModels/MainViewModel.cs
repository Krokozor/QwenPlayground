using System.Diagnostics;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPlayground.Core.Agent;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.Mcp;
using QwenPlayground.Core.Inference;
using QwenPlayground.Core.Main;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.Memory;
using QwenPlayground.Core.Probes;
using QwenPlayground.Core.Runtime;
using QwenPlayground.Core.SelfBuild;
using QwenPlayground.Core.Sessions;
using QwenPlayground.Core.Settings;
using QwenPlayground.Core.Tools;
namespace QwenPlayground.App.ViewModels;

public partial class MainViewModel : ObservableObject, IChatHost {
    // Композиционный корень (Core/Main): граф сервисов собирается там, UI — протокол-адаптер
    // (пузыри, команды, тонкие виды). Хуки UI — через UiHooks в конструкторе.
    private readonly Main _main;

    /// <summary>UI-диспетчер ходов (heartbeat/wake/flush видны списком, не одной строкой).</summary>
    public TurnPanel TurnsPanel { get; private set; } = null!;
    // UI-таймеры качают Core-контроллеры (heartbeat, draft) — Core без WPF.
    private System.Windows.Threading.DispatcherTimer _draftTimer;
    // Оконный интерактив инструментов (подтверждение shell) поверх FSM — провайдеры окон,
    // поэтому живёт в App (Core не знает про окна).
    private readonly ChatInteraction _interaction;

    // Flush-векторизация памяти (NekoBot): фоновая до-классификация фактов без слоёв/с устаревшей
    // версией словаря. Троттлинг — раз в минуту, до 2 фактов за проход; в горячем потоке чата не бегает.
    private DateTime _lastMemoryFlushAt = DateTime.MinValue;
    private bool _memoryFlushInFlight;
    private static readonly TimeSpan MemoryFlushInterval = TimeSpan.FromMinutes(1);
    /// <summary>Вкладка «Диагностика»: состояние FSM, бюджет контекста, сборки, память.</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>Панель «Процессы»: фоновые процессы текущей сессии (detached shell + PTY), просмотр вывода и ручной kill.</summary>
    public ProcessesViewModel Processes { get; }

    /// <summary>Вкладка «Память»: витрина-валидатор классификации и реколла.</summary>
    public MemoryViewModel Memory { get; } = new();
    /// <summary>
    /// Вкладка «Суммаризация»: инспекция и правка резюме сессий, слоёв L1/L2/L3,
    /// промптов (config/prompts.json) и ре-прогоны суммаризации. Ходит в LLM через
    /// тот же эндпоинт и семплер, что и компакция (RunSummarizationCallAsync).
    /// </summary>
    public SummarizationViewModel Summarization { get; }

    /// <summary>
    /// Вкладка «Настройки»: свой DataContext (инкапсуляция — SettingsView/MemorySettingsView
    /// биндятся на него, а не на MainViewModel). Зеркала AppSettings + отложенный save.
    /// </summary>
    public SettingsViewModel Settings { get; } = new();

    /// <summary>Источник правды настроек — синглтон AppSettings.Get() (тонкие виды UI — в SettingsViewModel).</summary>
    private AppSettings S => AppSettings.Get();

    /// <summary>
    /// Окно чата (стадия A мультиоконного квеста): ядро разговора (сообщения, ввод,
    /// отправка, превью, статус) + LEGO-модули (сессии, полки, команды, проекция хода).
    /// Хостится во вкладке «Чат» главного окна; самодостаточен для переноса в отдельное
    /// окно (стадии B–D).
    /// </summary>
    public ChatViewModel Chat { get; }

    /// <summary>Индекс вкладки «Настройки» в главном окне (для перехода из шестерёнки чата).</summary>
    public const int SettingsTabIndex = 2;

    [ObservableProperty]
    private int _selectedTabIndex;

    // ── Субагент: кнопка в тулбаре (видна, пока окно субагента живо) ────────────────

    [ObservableProperty]
    private bool _subagentVisible;

    [ObservableProperty]
    private string _subagentTooltip = string.Empty;

    /// <summary>
    /// Состояние субагента (SubagentSpawner.Current) → флаги кнопки тулбара + встроенный
    /// чат в пузыре tool call: на спавне — VM в spawn-сообщение и раскрытие (видна живая
    /// работа), на завершении — сворачивание (отчёт ниже). Ручной шеврон не сбрасывается:
    /// после завершения CurrentChanged больше не приходит.
    /// </summary>
    private void OnSubagentChanged() {
        var state = _main.Subagents.Current;
        SubagentVisible = state is not null;
        SubagentTooltip = state is null
            ? string.Empty
            : state.IsRunning
                ? $"Субагент работает: {state.Title}"
                : $"Субагент завершён: {state.Title} (окно открыто)";
        if (state is not null) {
            var view = Chat.Messages.LastOrDefault(m => m.HasSpawnSubagentCall);
            if (view is not null) {
                if (Views.SubagentChatRegistry.Current is { } current && current.SessionId == state.SessionId)
                    view.SubagentChat = current.Chat;
                view.IsSubagentExpanded = state.IsRunning;
            }
        }
    }

    /// <summary>Открыть окно субагента. No-op, если субагента нет.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenSubagentWindow))]
    private void OpenSubagentWindow() => Views.SubagentWindowRegistry.OpenCurrent();

    private bool CanOpenSubagentWindow() => Views.SubagentWindowRegistry.HasOpener;

    /// <summary>
    /// Окно-POPOUT чата субагента (чат живёт в пузыре tool call, окно — второй вид той
    /// же VM): окно живо → Show + Activate; закрыто → новое окно на существующей VM.
    /// Субагент живёт в процессе до рестарта приложения.
    /// </summary>
    private void OpenSubagentWindowCore() {
        var state = _main.Subagents.Current;
        if (state is null)
        {
            return;
        }
        // Окно живо → показать.
        if (_subagentWindow is { } window)
        {
            if (!window.IsVisible)
            {
                window.Show();
            }
            window.Activate();
        }
        else
        {
            // Окно закрыто → popout на СУЩЕСТВУЮЩЕЙ VM (чат в пузыре не трогаем; второй
            // рантайм на сессии не плодим — VM одна).
            if (Views.SubagentChatRegistry.Current is not { } current || current.SessionId != state.SessionId)
            {
                return;
            }
            var title = string.IsNullOrWhiteSpace(state.Title) ? "Субагент" : $"Субагент — {state.Title}";
            _subagentWindow = Views.ChatWindow.CreateWindowFor(
                current.Chat, _main, QwenPlayground.Core.Inference.SlotAllocation.Subagent, state.SessionId, title);
            TrackSubagentWindow(_subagentWindow);
            _subagentWindow.Show();
        }
        // Окно открыто → сворачиваем встроенный чат в пузыре (разговор не дублируется).
        var view = Chat.Messages.LastOrDefault(m => m.HasSpawnSubagentCall && m.SubagentChat is not null);
        if (view is not null)
        {
            view.IsSubagentExpanded = false;
        }
    }

    /// <summary>Окно-попоут субагента живо; null — закрыто/ещё не было.</summary>
    private Views.ChatWindow? _subagentWindow;

    private void TrackSubagentWindow(Views.ChatWindow window) {
        window.Closed += (_, _) => _subagentWindow = null;
    }

    /// <summary>
    /// Pigeon: авто-подключение при старте (endpoint из настроек + pigeon.json сессии).
    /// Ошибка не роняет старт — лог в RebuildEventLog.App, пользователь подключится тулом.
    /// Ретраим, пока не получится: сервер может ещё не быть поднят (лаунчер стартует
    /// pigeon позже приложения), и молчаливый отказ здесь означает пустую комнату.
    /// </summary>
    // Инкрементальный backoff для auto-connect: 60s → 2min → 5min → 10min (capped).
    // Ручной реконнект (pigeon_connect) сбрасывает индекс (ResetPigeonRetry), чтобы
    // следующий цикл начал с 60s. Без backoff спам «connect failed» каждые 60s
    // (инцидент 2026-10-26: попытки 94-97, ×3 в логе, сервер не запущен).
    private static readonly int[] PigeonRetryDelaysMs = { 60_000, 120_000, 300_000, 600_000 };
    private static int _pigeonRetryIndex;

    /// <summary>Сброс backoff-индекса (вызывается при ручном реконнекте pigeon_connect).</summary>
    public static void ResetPigeonRetry() => _pigeonRetryIndex = 0;

    private async Task AutoConnectPigeonAsync(string dir, string endpoint) {
        while (true)
        {
            // Уже подключено (гонка с другим путём/параллельным циклом) — это ЦЕЛЕВОЕ
            // состояние, а не ошибка. Сбрасываем backoff-индекс.
            if (QwenPlayground.Core.Pigeon.PigeonSession.For(dir) is { Connected: true })
            {
                RebuildEventLog.App("pigeon: auto-connect ok (already connected)");
                _pigeonRetryIndex = 0;
                return;
            }
            string? error = null;
            try
            {
                error = await QwenPlayground.Core.Pigeon.PigeonSession.ConnectAsync(dir, endpoint);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }
            if (error is null)
            {
                RebuildEventLog.App("pigeon: auto-connect ok");
                _pigeonRetryIndex = 0;
                return;
            }
            // ConnectAsync вернул «Already connected» как ошибку (сессия подключилась
            // между предпроверкой и вызовом) — считаем успехом, не ретраим.
            if (error.StartsWith("Already connected", StringComparison.Ordinal))
            {
                RebuildEventLog.App("pigeon: auto-connect ok (already connected)");
                _pigeonRetryIndex = 0;
                return;
            }
            var delayMs = PigeonRetryDelaysMs[Math.Min(_pigeonRetryIndex, PigeonRetryDelaysMs.Length - 1)];
            RebuildEventLog.App($"pigeon: auto-connect failed (attempt {_pigeonRetryIndex + 1}): {error} — retry in {delayMs / 1000} s");
            await Task.Delay(delayMs);
            _pigeonRetryIndex++;
        }
    }

    public MainViewModel() {
        StartupTrace.Log("MainViewModel ctor: begin");
        // Композиционный корень (Core/Main): граф сервисов собирается там (единственное
        // место, знающее порядок). Хуки UI — через UiHooks: фасад не знает про WPF.
        // Хуки чата ссылаются на Chat лямбдами (лениво): Chat создаётся ниже, хуки
        // срабатывают только после конструирования.
        _main = new Main(new UiHooks(
            status => Chat!.StatusText = status,
            generating => Chat!.IsGenerating = generating,
            () => Chat!.InputText,
            text => Chat!.InputText = text,
            () => Chat!.SaveCurrent(),
            prompt => Chat!.RunHeartbeatTurnAsync(prompt),
            FlushMemoryVectorsAsync,
            () => { Chat!.Shelves.Refresh(); Chat!.QcpMenu.Refresh(); }, // меню должно показать снятые полки и смену статуса QCP-модулей
            () => System.Windows.Application.Current?.Shutdown(),
            () => Chat!.GetQueuedMessage()),
            typeof(AgentTool).Assembly, // Core: базовые инструменты
            typeof(MainViewModel).Assembly); // App: UI-инструменты (screenshot, switch_tab)
        // Окно чата: ядро разговора + LEGO-модули (сессии/полки/команды/проекция хода).
        // Старт чата — после присваивания: Core во время RestoreLast колбэкает хук ввода,
        // который идёт через Chat (в конструкторе Chat ещё null).
        Chat = new(_main.Runtime, _main.Sessions, _main.Background,
            Settings.ScheduleSave, () => SelectedTabIndex = SettingsTabIndex,
            _main.KvCache, _main.Subagents);
        Chat.Initialize();
        // Pigeon (docs/MESSANGER.md): авто-подключение при старте — endpoint настроен и у
        // текущей сессии есть файл подключения (pigeon.json). Fire-and-forget на UI-контексте:
        // long-poll-цикл должен жить на UI-потоке (инвариант агентного кода).
        var pigeonEndpoint = AppSettings.Get().PigeonEndpoint;
        if (!string.IsNullOrWhiteSpace(pigeonEndpoint))
        {
            // Every session that has ever joined the room reconnects, not just the current
            // one — the roster is a list of agents, and a session that is merely not the
            // active window is still alive and should show up with its state.
            foreach (var info in _main.Sessions.List)
            {
                var pigeonDir = _main.Sessions.DirectoryFor(info.Id);
                if (File.Exists(Path.Combine(pigeonDir, "pigeon.json")))
                    _ = AutoConnectPigeonAsync(pigeonDir, pigeonEndpoint);
            }
        }
        // Почта: авто-старт монитора, если настроена (refresh token или пароль + Enabled).
        // Poll-цикл на UI-контексте (инвариант: агентный код на UI-потоке).
        if (QwenPlayground.Core.Mail.MailSettings.Configured)
        {
            QwenPlayground.Core.Mail.MailMonitor.TryStart();
            RebuildEventLog.App("mail: monitor started");
        }
        // Базовый снимок для runtime-синка (план, раздел 15): дальнейшие изменения
        // почты через set_setting/UI сверяются с этим снимком (MailRuntimeSync.Sync).
        Tools.MailRuntimeSync.Initialize();
        TurnsPanel = new TurnPanel(_main.Background.Turns);

        // Субагенты (spawn_subagent): исполнитель спавна живёт в UI (окно + ход),
        // KV-якорь вокруг хода — в Core (SubagentSpawner). Вызовы — на UI-потоке
        // (инвариант: агентный код исполняется на потоке UI).
        _main.Subagents.Runner = RunSubagentAsync;
        // Слой 2 (2026-11-27): subagent_send — исполняется в UI (находит чат по sessionId,
        // ход), БЕЗ KV-якоря (пересчёт main — шум).
        _main.Subagents.Sender = SendToSubagentAsync;
        // Слой 3 (2026-11-27): subagent_continue — continue-ход (ContinueLastAssistant).
        _main.Subagents.Continuer = ContinueSubagentAsync;
        // Кнопка «Субагент» в тулбаре: видимость/тултип из состояния спавнера.
        _main.Subagents.CurrentChanged += OnSubagentChanged;
        OnSubagentChanged();
        // Единая точка «открыть окно субагента» для всех кнопок (тулбар, пузырь tool call):
        // окно живо → Show+Activate, закрыто → reopening на той же сессии.
        Views.SubagentWindowRegistry.SetOpener(OpenSubagentWindowCore);
        // Запрошен перезапуск (rebuild_self) — выходим сами, не дожидаясь watchdog'а:
        // continuation хода держал бы UI-поток занятым, graceful-kill виснет, и рядом со
        // старым процессом запускается новый (два процесса — инцидент 2026-09-23).
        // Дальше — дело лаунчера (deploy-флоу: pointer → старт → handshake 30s → OK или
        // rollback): он и есть гарантия «прыжок удался или вернулись на старый островок».
        // НЕ запускать новую версию отсюда (self-launch): это обошло бы handshake/rollback
        // и скомпрометировало гарантию (инцидент 2026-10-02: попытка «починить» закрытый
        // лаунчер self-launch'ем отклонена владельцем — см. RebuildSelfTool, safety model).
        _main.RestartRequested = () =>
        {
            try
            {
                Chat.SaveCurrent();
            }
            catch
            {
                // Сохранение best-effort: выход важнее.
            }
            // Деплоер — headless-инстанс лаунчера (pointer-режим: ждёт exit старого
            // процесса → pointer → старт → handshake 30s → OK или rollback). Запускаем
            // ЕГО, а не «надеемся на GUI»: GUI-лаунчер не наблюдает выход приложения
            // (это была ошибка модели 2026-10-02). Раньше деплоер запускался только в
            // turn-end-пути (TurnPipeline.RestartInto); mid-turn-выход (Shutdown во
            // время await тула) уходил без деплоера — клиент лежал до ручного старта
            // (инциденты 2026-10-02 01:07 и 03:51). Consume — только после успешного
            // Process.Start: иначе запрос остаётся для turn-end-пути (второго деплоера
            // не будет — файл один, consumer один, всё на UI-потоке).
            try
            {
                var buildId = QwenPlayground.Core.SelfBuild.SelfBuildService.PeekRestartRequest();
                if (!string.IsNullOrEmpty(buildId))
                {
                    var launcher = Path.Combine(
                        QwenPlayground.Core.SelfBuild.SelfBuildPaths.LauncherDir, "QwenPlayground.Launcher.exe");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = launcher,
                        Arguments = $"{Environment.ProcessId} {buildId}",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    QwenPlayground.Core.SelfBuild.SelfBuildService.ConsumeRestartRequest();
                    QwenPlayground.Core.SelfBuild.RebuildEventLog.App(
                        $"rebuild: RestartRequested — deployer (headless launcher) started for {buildId}; self-exit");
                }
            }
            catch (Exception exception)
            {
                QwenPlayground.Core.SelfBuild.RebuildEventLog.App(
                    $"rebuild: RestartRequested — deployer start FAILED ({exception.Message}) — запрос остаётся, turn-end-путь попробует ещё раз");
            }
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                () => System.Windows.Application.Current?.Shutdown());
        };

        // Интерактив инструментов (подтверждение shell) — pull-модель: оконные
        // провайдеры живут в ChatInteraction (App), Core не знает про окна и FSM.
        _interaction = new ChatInteraction(_main.ChatState, () => Chat);
        _interaction.Register();

        // Агент ждёт решения (карточка подтверждения) — фокус главного окна
        // (настройка FocusOnConfirmation, дефолт вкл): карточка не спавнит окно,
        // без внимания пользователь может не заметить, что его ждут.
        Chat.AttentionRequired += () => WindowAttention.Focus(System.Windows.Application.Current.MainWindow);

        // Таймер — за UI (Core-класс без таймера): интервал перечитывается на каждом
        // тике, поэтому смена в настройках действует без рестарта (как раньше).
        _draftTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(_main.Draft.IntervalSeconds) };
        _draftTimer.Tick += (_, _) =>
        {
            _draftTimer.Interval = TimeSpan.FromSeconds(_main.Draft.IntervalSeconds);
            _main.Draft.Tick();
        };
        _main.Lifecycle.Register(new DelegateAppService("draft",
            start: () => _draftTimer.Start(),
            shutdown: () => { _draftTimer.Stop(); _main.Draft.Flush(); }));

        // Вкладка «Диагностика»: стекло в состояние FSM, бюджет контекста, KV-слоты, сборки, память.
        Diagnostics = new DiagnosticsViewModel(
        _main.ChatState,
        () => _main.ServerProps.LastActualPromptTokens(_main.Log),
        () => EffectiveContextSize,
        () => S.MaxTokens,
        _main.KvCache,
        () => _main.Sessions.CurrentSlotId,
        _main.Memory);

        // Вкладка «Процессы»: фоновые процессы текущей сессии (detached shell + PTY).
        Processes = new ProcessesViewModel(() => _main.Sessions.DirectoryFor(_main.Sessions.CurrentId));

        // Вкладка «Суммаризация»: ре-прогоны и редактирование резюме/слоёв/промптов.
        Summarization = new SummarizationViewModel(RunSummarizationCallAsync, _main);

        // MCP: хук перерегистрации тулов (mcp_reload) вызывается из Core на фоновом
        // потоке; реестр владеет UI, поэтому мутация — на UI-потоке (паттерн
        // AgentInteraction: маршрут интерактива регистрирует владелец UI).
        McpService.ReRegisterTools = () =>
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher is { } dispatcher)
            {
                dispatcher.Invoke(RegisterMcpTools);
            }
            else
            {
                RegisterMcpTools();
            }
        };
        // Начальная регистрация: ждём завершения MCP-init (любой исход) и регистрируем
        // на UI-потоке. `this` захватывается напрямую — VM конструируется на UI-потоке,
        // искать MainWindow.DataContext не нужно (headless-харнес: Application.Current
        // null — регистрация не нужна, тулы не в реестре).
        _ = McpService.Ready.ContinueWith(_ =>
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app is null) return;
                StartupTrace.Log("MCP: RegisterMcpTools begin (UI thread)");
                var sw = Stopwatch.StartNew();
                app.Dispatcher.Invoke(RegisterMcpTools);
                StartupTrace.Log($"MCP: RegisterMcpTools done ({sw.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                // Гонка с закрытием (диспетчер остановлен) — регистрировать некуда.
                StartupTrace.Log($"MCP: initial registration skipped: {ex.Message}");
            }
        }, TaskScheduler.Default);

        // QCP (docs/QCP.md): хук перерегистрации тулов (qcp_reload / авто-рестарт) — как MCP.
        QwenPlayground.Core.Qcp.QcpService.ReRegisterTools = () =>
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher is { } dispatcher)
            {
                dispatcher.Invoke(RegisterQcpTools);
            }
            else
            {
                RegisterQcpTools();
            }
        };
        // Начальная регистрация QCP-тулов: ждём завершения QCP-init (любой исход).
        _ = QwenPlayground.Core.Qcp.QcpService.Ready.ContinueWith(_ =>
        {
            try
            {
                var app = System.Windows.Application.Current;
                if (app is null) return;
                StartupTrace.Log("QCP: RegisterQcpTools begin (UI thread)");
                var sw = Stopwatch.StartNew();
                app.Dispatcher.Invoke(RegisterQcpTools);
                StartupTrace.Log($"QCP: RegisterQcpTools done ({sw.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                StartupTrace.Log($"QCP: initial registration skipped: {ex.Message}");
            }
        }, TaskScheduler.Default);

        // Heartbeat: per-chat контроллер (rt.Heartbeat, решение владельца 2026-10-16) —
        // тики качает UI-таймер САМОГО чата (ChatViewModel), здесь таймера нет.

        // Настройки: закрытие приложения — единственный синхронный flush (дебаунс не гарантирован).
        _main.Lifecycle.Register(new DelegateAppService("настройки", shutdown: () => Settings.FlushSettingsSave()));
        // Pigeon: выход приложения — разлогин всех чатов (решение владельца, 2026-10-16):
        // идентичности уходят в оффлайн сразу, а не через 45-с heartbeat-таймаут сервера.
        _main.Lifecycle.Register(new DelegateAppService("pigeon",
            shutdown: () => QwenPlayground.Core.Pigeon.PigeonSession.DisconnectAll()));
        // Почта: выход приложения — остановка монитора (poll-цикл + IMAP-соединение).
        _main.Lifecycle.Register(new DelegateAppService("mail",
            shutdown: () => QwenPlayground.Core.Mail.MailMonitor.Stop()));
        // Настройки, изменённые агентом изнутри (инструмент set_setting): живой экземпляр уже
        // обновлён и записан, остаётся перерисовать биндинг. Событие может прийти из
        // agent-потока → маришализуем на Dispatcher (см. OnSettingsChangedExternally).
        SettingsStore<AppSettings>.Changed += OnSettingsChangedExternally;
        // Эндпоинт сменился в настройках — реакция чата: CanExecute SendCommand.
        Settings.EndpointChanged += () => Chat.SendCommand.NotifyCanExecuteChanged();
        StartupTrace.Log("MainViewModel ctor: lifecycle StartAll");
        _main.Lifecycle.StartAll();
        StartupTrace.Log("MainViewModel ctor: done");

        // Саморебилд индикатор v2
        var lastBuild = StateBlockBuilder.LastBuild();

        if (lastBuild is not null) {
            Chat.StatusText = $"⚡ Сборка {lastBuild.Id} | Режим бога активирован";
        }

        // Контекст краха: каждая запись CrashLog несёт «что делалось в момент смерти»
        // (активные ходы, сессия, FSM) — картину не придётся собирать по кускам.
        CrashLog.AddContextProvider(BuildCrashContext);

        // Предыдущий запуск закончился крахом — не даём проскочить незаметно.
        if (File.Exists(CrashLog.LastCrashFile) &&
            (DateTime.Now - File.GetLastWriteTime(CrashLog.LastCrashFile)).TotalHours < 24) {
            Chat.StatusText = "⚠ предыдущий запуск закончился крахом — logs/last-crash.log";
        }
    }

    /// <summary>Снимок «что происходило» для записей CrashLog (вызывается синхронно, без блокировок).</summary>
    private string BuildCrashContext() {
        var sb = new StringBuilder();
        sb.AppendLine($"session: {_main.Sessions.CurrentId}");
        sb.AppendLine($"chat FSM: {_main.ChatState.Current}; generating: {Chat.IsGenerating}");
        // QwenPlayground.Core.Runtime.TurnState: вложенный класс TurnState хода затеняет имя.
        var active = _main.Background.Turns.Turns
            .Where(t => t.State is QwenPlayground.Core.Runtime.TurnState.Queued
                or QwenPlayground.Core.Runtime.TurnState.Running)
            .ToList();
        if (active.Count == 0) {
            sb.AppendLine("active turns: none");
        }
        else {
            sb.AppendLine("active turns:");
            foreach (var turn in active) {
                sb.AppendLine($"  - {turn.Name}: {turn.State}");
                foreach (var line in turn.Journal.TakeLast(5)) {
                    sb.AppendLine($"      {line}");
                }
                if (turn.Error is not null) {
                    sb.AppendLine($"      error: {turn.Error}");
                }
            }
        }
        return sb.ToString();
    }

    /// <summary>Централизованная остановка сервисов при закрытии (LIFO, ошибки собираются).</summary>
    public List<string> Shutdown() {
        return _main.Lifecycle.ShutdownAll();
    }

    public void AnnounceRestarts() {
        if (!SelfBuildPaths.TryGetDeployedRunRoot(out var runRoot)) 
            return;        

        var unannounced = BuildJournal.Load(runRoot)
        .Where(e => e is { Announced: false, Status: "success" or "failed" })
        .ToList();
        if (unannounced.Count == 0) 
            return;        

        foreach (var entry in unannounced) {
            var outcome = entry.Status == "success"
            ? $"[перезапуск] сборка {entry.Id} успешно запущена."
            : BuildRestartFailureMessage(entry);
            if (_main.Log.Count > 0 && _main.Log[^1].Role == ChatRole.Tool) {
                _main.Log[^1].Content += "\n" + outcome;
            }

            else {
                _main.Log.Add(ChatMessage.Tool(outcome));
            }
        }

        BuildJournal.MarkAnnounced(runRoot, unannounced.Select(e => e.Id));

        Chat.RebuildMessageViews();
        Chat.SaveCurrent();
    }

    /// <summary>
    /// Сообщение о провале рестарта: причина + (если есть) свежий крах новой сборки —
    /// чтобы сразу было видно, в какой строке упало, без копания в logs/last-crash.log.
    /// </summary>
    private static string BuildRestartFailureMessage(BuildJournalEntry entry) {
        var sb = new StringBuilder();
        sb.Append($"[перезапуск] сборка {entry.Id} провалилась ({entry.FailureReason}). Выполнен откат на предыдущую версию.");
        if (!string.IsNullOrWhiteSpace(entry.CrashExcerpt)) {
            sb.Append("\n\n");
            sb.Append(entry.CrashExcerpt);
        }
        return sb.ToString();
    }
    public void ResumePendingChain() {
        var sw = Stopwatch.StartNew();
        StartupTrace.Log($"ResumePendingChain: begin (busy={_main.ChatState.IsBusy}, messages={_main.Log.Count}, last={(_main.Log.Count > 0 ? _main.Log[^1].Role.ToString() : "none")})");
        AnnounceRestarts();
        // Гвард по FSM, а не по IsGenerating: при Compacting/Awaiting* второй ход
        // бросил бы InvalidOperationException внутри Transition.

        // Ход прерван ПОСЕРЕДИНЕ tool-цепочки (rebuild/крах убил процесс): последний
        // Assistant имеет N tool-вызовов, но результатов меньше N. Синтезируем error-
        // результаты для осиротевших вызовов — иначе цепочка зависает навсегда (гвард
        // ниже видит только last == Tool), а модель не узнает, что вызовы не выполнены.
        if (!_main.ChatState.IsBusy)
        {
            for (var i = _main.Log.Count - 1; i >= 0; i--)
            {
                if (_main.Log[i].Role != ChatRole.Tool)
                {
                    if (_main.Log[i] is { Role: ChatRole.Assistant, ToolCalls: { Count: > 0 } calls })
                    {
                        var haveResults = _main.Log.Count - 1 - i;
                        for (var c = haveResults; c < calls.Count; c++)
                        {
                            _main.Log.Add(ChatMessage.Tool(
                                $"[инструмент {calls[c].Name} не завершён: приложение перезапускалось]"));
                        }
                        Chat.RebuildMessageViews();
                        Chat.SaveCurrent();
                    }
                    break; // важна только последняя не-Tool-сообщение
                }
            }
        }

        if (!_main.ChatState.IsBusy && _main.Log.Count > 0 && _main.Log[^1].Role == ChatRole.Tool) {
            StartupTrace.Log("ResumePendingChain: starting tool-chain continuation");
            _main.Background.Queue("продолжение цепочки tool", () => Chat.TurnView.GenerateAsync());
        }
        StartupTrace.Log($"ResumePendingChain: done ({sw.ElapsedMilliseconds}ms)");
    }

    /// <summary>
    /// Один изолированный LLM-вызов для вкладки «Суммаризация»: промпт рендерится
    /// через submit_result, токены стримятся наружу (onToken), результат вытаскивается
    /// структурно. Те же эндпоинт и семплер, что в компакции; трафик — в TrafficLog.
    /// Слот — слот суммаризуемой сессии (его передаёт вкладка): прогон на её KV.
    /// </summary>
    private async Task<string> RunSummarizationCallAsync(
    string userContent, string? system, Action<string>? onToken, CancellationToken cancellationToken, int? slotId) {
        var result = await _main.ServiceLlm.CompleteStructuredAsync(userContent, system, onToken, cancellationToken, slotId);
        return result ?? string.Empty;
    }

    /// <summary>
    /// Flush-векторизация памяти: факты без слоёв или со старой LayersVersion классифицируются
    /// на компаньон-модели на фоне (троттлинг + бюджет за проход), чтобы не забивать поток чата.
    /// Ошибки глотаются — не критичный путь; следующее сердцебиение повторит попытку.
    /// </summary>
    private async Task FlushMemoryVectorsAsync() {
        if (!S.MemoryEnabled || _memoryFlushInFlight || _main.ChatState.IsBusy) 
            return;
        
        if (DateTime.UtcNow - _lastMemoryFlushAt < MemoryFlushInterval) 
            return;
        
        _lastMemoryFlushAt = DateTime.UtcNow;
        _memoryFlushInFlight = true;

        try {
            var endpoint = S.CompanionEndpoint;
            var token = _main.Turns.ActiveToken;
            // Общий store Main (фаза 3, план 2026-09-28) — не новый экземпляр.
            var store = _main.Memory;
            var processed = await MemoryClassifier.FlushAsync(store, endpoint, AppSettings.Get().MemoryFlushBudget, token);

            if (processed > 0) {
                Chat.StatusText = $"🧠 память: векторизовано {processed} фактов";
            }

            else {
                // Все факты с векторами — надмозг переключается на поиск дубликатов.
                var scan = await MemorySimilarity.ScanPassAsync(
                store, _main.PairsStore, endpoint, AppSettings.Get().MemoryScanProbeBudget,
                (prompt, _, _, ct) => LlmProbeClient.ProbeAsync(endpoint, prompt, nProbs: 20, ct),
                token);

                var pending = new PairsStore(store.Root).Pending.Count;

                if (scan.QueuedSimilar > 0) {
                    Chat.StatusText = $"🧠 память: {scan.QueuedSimilar} похожих фактов ждут разрешения (memory_manage)";
                }

                else if (pending > 0 && scan.Probes > 0) {
                    Chat.StatusText = $"🧠 память: скан дубликатов, пар в очереди: {pending}";
                }
            }
        }

        catch (OperationCanceledException) {

        }

        catch {
            // flush — не критичный путь, повторится на следующем тике
        }

        finally {
            _memoryFlushInFlight = false;
        }
    }

    /// <summary>
    /// Настройки изменились извне (инструмент set_setting агента): живой экземпляр уже обновлён
    /// и записан на диск, остаётся перерисовать биндинг. Событие приходит из agent-потока —
    /// WPF-биндинг требует уведомлений на UI-потоке, поэтому маришализуем на Dispatcher.
    /// </summary>
    private void OnSettingsChangedExternally(AppSettings _) {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) {
            RefreshSettingsBindings();
        } else {
            dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(RefreshSettingsBindings));
        }
    }

    /// <summary>
    /// Перерисовать биндинги настроек после внешнего изменения: зеркала — SettingsViewModel
    /// (рефлексия по совпадению имени с AppSettings — новое поле подхватится само),
    /// остальное — чат (ReasoningEffortIndex живёт здесь, превью промпта).
    /// </summary>
    private void RefreshSettingsBindings() {
        Settings.RefreshAll();
        Chat.NotifyReasoningEffortChanged();
        Chat.RefreshPromptPreview();
        // Runtime-синк почты (план, раздел 15): set_setting стал писателем почтовых
        // настроек — сверяем монитор/кэши-соединения со снимком (UI-поток, идемпотентно).
        Tools.MailRuntimeSync.Sync();
    }

    /// <summary>
    /// Зарегистрировать MCP-тулы в реестре (вызывается после MCP init и при mcp_reload).
    /// </summary>
    internal void RegisterMcpTools()
    {
        var manager = McpService.Instance;
        if (manager is null) return;
        var (registered, warnings) = McpToolRegistrar.RegisterAll(_main.Tools, manager);
        System.Diagnostics.Debug.WriteLine($"[MCP] Registered {registered} tools.");
        foreach (var w in warnings)
            System.Diagnostics.Debug.WriteLine($"[MCP] WARNING: {w}");
    }

    /// <summary>
    /// Зарегистрировать QCP-тулы в реестре (docs/QCP.md; вызывается после QCP init и при qcp_reload).
    /// </summary>
    internal void RegisterQcpTools()
    {
        var manager = QwenPlayground.Core.Qcp.QcpService.Instance;
        if (manager is null) return;
        var (registered, warnings) = QwenPlayground.Core.Qcp.QcpToolRegistrar.RegisterAll(_main.Tools, manager);
        System.Diagnostics.Debug.WriteLine($"[QCP] Registered {registered} tools.");
        foreach (var w in warnings)
            System.Diagnostics.Debug.WriteLine($"[QCP] WARNING: {w}");
    }


    /// <summary>
    /// Эффективный размер окна: реальный n_ctx сервера (если известен), иначе настроенный
    /// ContextSize. Для проверки «влезет ли» сравниваем именно с ним — это то, что реально
    /// спрашивает сервер.
    /// </summary>
    private int EffectiveContextSize => Math.Min(S.ContextSize, _main.ServerProps.NContext ?? S.ContextSize);

    // ── Субагенты (spawn_subagent) ───────────────────────────────────────────────────

    /// <summary>
    /// Исполнитель спавна (регистрация в SubagentSpawner): встроенный чат с pinned-
    /// рантаймом (профиль «subagent», слот SlotAllocation.Subagent) БЕЗ окна — чат
    /// рендерится в пузыре tool call (MessageViewModel.SubagentChat), окно — опциональный
    /// popout. Задача — первое сообщение, синхронный ход, отчёт — последнее assistant-
    /// сообщение. Слот субагента чистится в конце хода (как раньше — при закрытии окна).
    /// </summary>
    private async Task<QwenPlayground.Core.Subagents.SubagentRunResult> RunSubagentAsync(QwenPlayground.Core.Subagents.SubagentSpec spec, CancellationToken cancellationToken) {
        var (chat, sessionId) = Views.ChatWindow.CreatePinnedChat(
            _main, () => System.Windows.Application.Current?.Shutdown(),
            slotId: QwenPlayground.Core.Inference.SlotAllocation.Subagent,
            promptKey: QwenPlayground.Core.Runtime.ChatProfileSet.SubagentPromptKey);
        Views.SubagentChatRegistry.SetCurrent(sessionId, chat);
        // Карточка субагента живёт в его чате (встроенный пузырь в главном окне + popout):
        // фокус главного окна — базовая линия; popout, если открыт, фокусируется поверх
        // (его подписка добавляется позже — в конструкторе окна).
        chat.AttentionRequired += () => WindowAttention.Focus(System.Windows.Application.Current.MainWindow);
        // Состояние для кнопки в тулбаре: RAW-название (без префикса «Субагент — ») —
        // тултип «Субагент работает: {title}», заголовок popout-окна собирается сам.
        const string prefix = "Субагент — ";
        var rawTitle = string.IsNullOrEmpty(spec.Title)
            ? string.Empty
            : spec.Title.StartsWith(prefix, StringComparison.Ordinal) ? spec.Title[prefix.Length..] : spec.Title;
        _main.Subagents.SetCurrent(sessionId, rawTitle, isRunning: true);
        chat.InputText = spec.Task;
        try {
            await chat.SendCommand.ExecuteAsync(null);
        }
        finally {
            chat.SaveCurrent();
            // Слот субагента (3): KV вычищаем в конце хода (раньше — при закрытии окна).
            // AWAIT (фаза 2, план 2026-09-28): fire-and-forget оставлял race — второй
            // спавн мог стартовать, пока erase ещё летит. Ошибки не критичны (слот с
            // медиа, сервер без флага) — в events-лог, не в краш хода.
            try {
                await _main.KvCache.EraseSlotAsync(QwenPlayground.Core.Inference.SlotAllocation.Subagent);
            }
            catch (Exception exception) {
                QwenPlayground.Core.Crash.AppEventLog.Log($"Subagent: erase слота 3 не удался: {exception.Message}");
            }
            // Лизинг снят (ClearCurrent): второй спавн возможен без рестарта процесса.
            _main.Subagents.ClearCurrent(sessionId);
        }
        var last = chat.Log.LastOrDefault(m => m.Role == ChatRole.Assistant);
        return new QwenPlayground.Core.Subagents.SubagentRunResult(BuildSubagentReport(last), sessionId);
    }

    /// <summary>
    /// Честный отчёт субагента (слой 1, план 2026-11-27): если финальный Content пустой,
    /// не «(без финального сообщения)», а диагностика — уткнулся ли в лимит генерации
    /// (CompletionTokens ≈ MaxTokens), незакрыт ли think (умер посреди мысли), оборван ли
    /// стрим — и хвост reasoning, чтобы main видел, где именно субагент остановился.
    /// </summary>
    private static string BuildSubagentReport(ChatMessage? last)
    {
        if (last is null)
        {
            return "(субагент не дал ни одного assistant-сообщения)";
        }
        if (!string.IsNullOrWhiteSpace(last.Content))
        {
            return last.Content;
        }

        var sb = new StringBuilder();
        sb.AppendLine("⚠️ Субагент не дал финального ответа. Диагностика:");
        var gen = last.Generation;
        if (gen is not null)
        {
            if (gen.CompletionTokens is { } ct && gen.MaxTokens is { } mt && ct >= mt)
            {
                sb.AppendLine($"- Уткнулся в лимит генерации: CompletionTokens={ct} / MaxTokens={mt}.");
            }
            if (gen.StreamAborted)
            {
                sb.AppendLine("- Стрим оборван сервером (крах/таймаут/перезапуск llama.cpp) — ответ, вероятно, неполный.");
            }
        }
        if (!last.ThinkingClosed)
        {
            sb.AppendLine("- Think-блок незакрыт — субагент «умер посреди мысли».");
            var reasoning = last.Reasoning ?? string.Empty;
            if (reasoning.Length > 0)
            {
                const int tailMax = 1000;
                var tail = reasoning.Length > tailMax ? reasoning[^tailMax..] : reasoning;
                sb.AppendLine("Хвост его рассуждений:");
                sb.AppendLine(tail);
            }
        }
        sb.AppendLine("Подсказка: можно направить субагента продолжить с того места, где он остановился.");
        return sb.ToString();
    }

    /// <summary>
    /// Исполнитель subagent_send (слой 2, 2026-11-27): находит живого субагента по
    /// sessionId, шлёт сообщение, синхронный ход, отчёт (честный, как у spawn). БЕЗ
    /// KV-якоря — пересчёт main после хода — шум для длинных задач (решение владельца).
    /// Гвард «один идущий за раз» (слот 3): если какой-то субагент уже идёт — отказ.
    /// </summary>
    private async Task<string> SendToSubagentAsync(string sessionId, string message, CancellationToken cancellationToken)
    {
        sessionId = sessionId.Trim();
        message = message.Trim();
        if (sessionId.Length == 0)
        {
            return "subagent_send: sessionId is empty — specify which subagent to send the message to.";
        }
        if (message.Length == 0)
        {
            return "subagent_send: message is empty — what should the subagent do?";
        }

        // Гвард «один идущий за раз» (слот 3 единственный): если какой-то субагент уже
        // идёт — новый ход на том же слоте = конфликт. Отказываем явно.
        if (_main.Subagents.Current is { } existing)
        {
            return $"subagent_send: a subagent is already running ({existing.Title}). " +
                   "Wait for it to finish before sending another message.";
        }

        if (!Views.SubagentChatRegistry.TryGet(sessionId, out var chat))
        {
            return $"subagent_send: subagent {sessionId} not found (chat not alive in this process). " +
                   "It may have been created in a previous run — check subagents.md or the sessions folder.";
        }

        _main.Subagents.SetCurrent(sessionId, string.Empty, isRunning: true);
        chat.InputText = message;
        try
        {
            await chat.SendCommand.ExecuteAsync(null);
        }
        finally
        {
            chat.SaveCurrent();
            try
            {
                await _main.KvCache.EraseSlotAsync(QwenPlayground.Core.Inference.SlotAllocation.Subagent);
            }
            catch (Exception exception)
            {
                QwenPlayground.Core.Crash.AppEventLog.Log($"Subagent: erase слота 3 не удался: {exception.Message}");
            }
            _main.Subagents.ClearCurrent(sessionId);
        }
        var last = chat.Log.LastOrDefault(m => m.Role == ChatRole.Assistant);
        return BuildSubagentReport(last);
    }

    /// <summary>
    /// Исполнитель subagent_continue (слой 3, 2026-11-27): находит живого субагента по
    /// sessionId, проводит continue-ход (ContinueLastAssistant — «дальше, где остановился»),
    /// возвращает честный отчёт. Для случая, когда последний ход оборвался/пустой.
    /// Гвард «один идущий за раз» (слот 3). БЕЗ KV-якоря.
    /// </summary>
    private async Task<string> ContinueSubagentAsync(string sessionId, CancellationToken cancellationToken)
    {
        sessionId = sessionId.Trim();
        if (sessionId.Length == 0)
        {
            return "subagent_continue: sessionId is empty — specify which subagent to continue.";
        }

        if (_main.Subagents.Current is { } existing)
        {
            return $"subagent_continue: a subagent is already running ({existing.Title}). " +
                   "Wait for it to finish before continuing another.";
        }

        if (!Views.SubagentChatRegistry.TryGet(sessionId, out var chat))
        {
            return $"subagent_continue: subagent {sessionId} not found (chat not alive in this process).";
        }

        _main.Subagents.SetCurrent(sessionId, string.Empty, isRunning: true);
        try
        {
            await chat.ContinueTurnAsync();
        }
        finally
        {
            chat.SaveCurrent();
            try
            {
                await _main.KvCache.EraseSlotAsync(QwenPlayground.Core.Inference.SlotAllocation.Subagent);
            }
            catch (Exception exception)
            {
                QwenPlayground.Core.Crash.AppEventLog.Log($"Subagent: erase слота 3 не удался: {exception.Message}");
            }
            _main.Subagents.ClearCurrent(sessionId);
        }
        var last = chat.Log.LastOrDefault(m => m.Role == ChatRole.Assistant);
        return BuildSubagentReport(last);
    }
}
