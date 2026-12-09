using System.Text.Json.Nodes;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Static holder for the QcpServerManager instance (docs/QCP.md). Зеркало McpService:
/// инициализация на старте, dispose на выходе, ReRegisterTools-хук для UI.
///
/// Плюс QCP-специфика:
/// - Wake-роутинг: EventReceived клиента → wake-политика (declarative + "error всегда")
///   → существующий Heartbeat.Wake (паттерн pigeon/mail/detach). QCP не изобретает wake —
///   он кормит уже существующую систему пробуждений.
/// - Ambient state: StateLine клиента читается QcpStateAnnouncer (pull, per-render).
///
/// MVP: wake рутится в main-окно (QCP-модуль — процессный ресурс, как почта). Per-chat
/// роутинг (по chat GUID) — future enhancement.
/// </summary>
public static class QcpService
{
    /// <summary>
    /// Текущий менеджер. internal set — для тестов (InternalsVisibleTo); в рантайме
    /// устанавливается только InitializeAsync/ShutdownAsync.
    /// </summary>
    public static QcpServerManager? Instance { get; internal set; }

    /// <summary>Completes when initial QCP connection is done (success or failure).</summary>
    public static Task Ready { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Хук UI: перерегистрировать QCP-тулы в реестре (qcp_reload). Как McpService.ReRegisterTools.
    /// null — UI нет (Harness/тесты).
    /// </summary>
    public static Action? ReRegisterTools;

    // Wake-роутинг: регистрируется композиционным корнем (Main.cs), как MailMonitor.RegisterMain.
    private static Func<bool>? _mainIsBusy;
    private static Action<string>? _mainWake;
    private static Func<string?>? _mainSessionDir;

    /// <summary>
    /// Зарегистрировать main-окно как wake-приёмник QCP-событий (паттерн MailMonitor.RegisterMain).
    /// QCP-модуль — процессный ресурс, поэтому события будят main (MVP; per-chat — future).
    /// <paramref name="sessionDir"/> — каталог активной сессии: туда сохраняются бинарные
    /// фреймы события, чтобы агент мог открыть их (load_image) из wake-промпта.
    /// </summary>
    public static void RegisterMain(Func<bool> isBusy, Action<string> wake, Func<string?>? sessionDir = null)
    {
        _mainIsBusy = isBusy;
        _mainWake = wake;
        _mainSessionDir = sessionDir;
    }

    // Reverse query (docs/QCP.md §12): модуль спрашивает состояние harness'а.
    private static Func<string, JsonNode?, Task<JsonNode?>>? _queryHandler;

    /// <summary>
    /// Зарегистрировать handler reverse-query (модуль → harness). Вызывается при каждом
    /// query-кадре: (name, payload) → response payload. null — query отвечается ошибкой.
    /// </summary>
    public static void RegisterQueryHandler(Func<string, JsonNode?, Task<JsonNode?>> handler)
    {
        _queryHandler = handler;
        // Выставить на уже подключённые клиенты (если handler регистрируется после коннекта).
        var manager = Instance;
        if (manager is not null)
        {
            foreach (var (_, client) in manager.Clients)
                client.QueryHandler = handler;
        }
    }

    public static async Task InitializeAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Ready = tcs.Task;
        try
        {
            StartupTrace.Log("QCP init: begin (background)");
            Instance = new QcpServerManager();
            await Instance.ConnectAllAsync();
            StartupTrace.Log("QCP init: ConnectAllAsync done");

            // Подписка на события (wake-роутинг) — в QcpServerManager.ConnectCoreAsync
            // (каждый новый клиент: первый коннект и переподключение).
            // Авто-рестарт — opt-in (QcpServerConfig.AutoRestart), supervisor в QcpServerManager.

            var clients = Instance.Clients;
            if (clients.Count > 0)
            {
                var tools = Instance.GetAllTools();
                DiagnosticsLog.Log($"QCP: connected {clients.Count} module(s), {tools.Count} tool(s): " +
                    string.Join(", ", tools.Select(t => t.NamespacedName)));
            }
            else
            {
                DiagnosticsLog.Log("QCP: no modules connected — agent runs without QCP tools (use qcp_reload to connect)");
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"QCP: init failed: {ex}");
            AnnouncementBoard.Push("qcp-init",
                $"QCP-инициализация упала: {ex.Message} — QCP-тулы недоступны (qcp_reload попробует подключиться).");
        }
        finally
        {
            tcs.TrySetResult();
        }
    }

    public static async Task ShutdownAsync()
    {
        if (Instance is not null)
        {
            await Instance.DisconnectAllAsync();
            Instance = null;
        }
    }

    // ── Wake-роутинг ──

    /// <summary>Подписка на EventReceived клиента (вызывается при коннекте и переподключении).</summary>
    internal static void SubscribeEvents(QcpClient client)
    {
        // Отписка не нужна: клиент живёт до dispose, после dispose события не приходят.
        client.EventReceived += evt => OnEventReceived(client, evt);
        // Reverse query: выставить текущий handler (если зарегистрирован).
        client.QueryHandler = _queryHandler;
    }

    private static void OnEventReceived(QcpClient client, QcpEvent evt)
    {
        var name = evt.Envelope.Name ?? "";
        DiagnosticsLog.Log($"QCP '{client.Name}': event '{name}' ({evt.Binaries.Count} bin)");

        if (!ShouldWake(client, name))
            return; // ambient / log-only — не будим

        var isBusy = _mainIsBusy;
        var wake = _mainWake;
        if (isBusy is null || wake is null)
            return; // main-окно не зарегистрировано (headless/тесты)

        if (isBusy())
            return; // busy-гвард (как в Heartbeat.Wake)

        // Бинарные фреймы события (рендеры) сохраняем в файлы сессии и даём пути в
        // wake-промпте: Heartbeat.Wake принимает только текст, поэтому авто-вложение
        // в пузырь (как у tool-ответов) здесь недоступно — агент откроет через load_image.
        var paths = SaveEventBinaries(client.Name, evt);
        wake(BuildWakeMessage(client, evt, paths));
    }

    /// <summary>
    /// Сохраняет бинарные фреймы события в <c>&lt;session&gt;/artifacts/qcp/events/</c>
    /// (без сессии — в <c>logs/qcp/events/</c>). Возвращает пути (best-effort).
    /// </summary>
    private static List<string> SaveEventBinaries(string module, QcpEvent evt)
    {
        var paths = new List<string>();
        if (evt.Binaries.Count == 0)
            return paths;

        try
        {
            var session = _mainSessionDir?.Invoke();
            var dir = !string.IsNullOrWhiteSpace(session)
                ? Path.Combine(session, "artifacts", "qcp", "events")
                : Path.Combine(QwenPlayground.Core.SelfBuild.SelfBuildPaths.WorkspaceRoot, "logs", "qcp", "events");
            Directory.CreateDirectory(dir);

            var ts = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var invalid = Path.GetInvalidFileNameChars();
            foreach (var bin in evt.Binaries)
            {
                var safeId = new string(bin.Id.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
                var path = Path.Combine(dir, $"{module}_{ts}_{safeId}.{QcpFrame.ExtensionFor(bin.MimeTag)}");
                File.WriteAllBytes(path, bin.Data);
                paths.Add(path);
            }
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"QCP '{module}': failed to save event binaries: {ex.Message}");
        }
        return paths;
    }

    /// <summary>
    /// Wake-политика (docs/QCP.md §5.1/§6.2): <c>error</c> будит всегда; остальное — по
    /// декларативному <c>wake</c> в capabilities (не найдено — не будим).
    /// </summary>
    private static bool ShouldWake(QcpClient client, string eventName)
    {
        if (string.Equals(eventName, "error", StringComparison.OrdinalIgnoreCase))
            return true;
        var info = client.Capabilities?.Events.FirstOrDefault(e =>
            string.Equals(e.Name, eventName, StringComparison.OrdinalIgnoreCase));
        return info?.Wake ?? false;
    }

    /// <summary>Промпт для wake: модуль + event + payload + сохранённые бинарники (пути).</summary>
    private static string BuildWakeMessage(QcpClient client, QcpEvent evt, IReadOnlyList<string> binaryPaths)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"[qcp:{client.Name}] event '{evt.Envelope.Name}': ");
        var payload = evt.Envelope.Payload;
        sb.Append(payload is null ? "(no payload)" :
            payload.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = false }));
        if (binaryPaths.Count > 0)
        {
            sb.Append($" (+{binaryPaths.Count} binary frame(s) saved — open with load_image if relevant:");
            foreach (var path in binaryPaths)
                sb.Append(' ').Append(path);
            sb.Append(')');
        }
        else if (evt.Binaries.Count > 0)
        {
            sb.Append($" (+{evt.Binaries.Count} binary frame(s), save failed — see logs)");
        }
        return sb.ToString();
    }
}
