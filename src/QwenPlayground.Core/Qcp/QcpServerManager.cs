using System.Text.Json.Nodes;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.Settings;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// Lifecycle всех QCP-модулей (docs/QCP.md). ConnectAllAsync на старте, опциональный
/// авто-рестарт (supervisor, <c>AutoRestart</c>, по умолчанию выключен), namespaced-тулы,
/// ReRegisterTools после переподключения. Lazy-reconnect нет: мёртвый модуль — явная
/// ошибка до qcp_reload (иначе он бы мешал ребилду модуля).
///
/// QCP-модуль — наш процесс (не сторонний MCP): length-prefixed кадры, capabilities,
/// 0..N бинарных фреймов, events (wake), ambient state.
/// </summary>
public sealed class QcpServerManager
{
    private readonly Dictionary<string, QcpClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<QcpClient>> _connecting = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>Источник конфигов (по умолчанию settings; тесты подставляют свой).</summary>
    private readonly Func<IReadOnlyList<QcpServerConfig>> _moduleSource;

    /// <summary>Модули, отключённые вручную: supervisor не должен их «воскрешать» до ConnectAsync.</summary>
    private readonly HashSet<string> _stoppedManually = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Когда можно повторить авто-рестарт после неудачи (backoff).</summary>
    private readonly Dictionary<string, DateTime> _nextRestartAttempt = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _supervisorCts;
    private Task? _supervisorTask;

    /// <summary>Период проверки «умер ли модуль» у нового optional auto-restart.</summary>
    private static readonly TimeSpan SupervisorInterval = TimeSpan.FromSeconds(5);

    /// <summary>Пауза после неудачной попытки авто-рестарта (не долбим мёртвый модуль).</summary>
    private static readonly TimeSpan RestartBackoff = TimeSpan.FromSeconds(15);

    public QcpServerManager() : this(static () => AppSettings.Get().QcpModules)
    {
    }

    internal QcpServerManager(Func<IReadOnlyList<QcpServerConfig>> moduleSource)
    {
        _moduleSource = moduleSource;
    }


    /// <summary>
    /// Таймаут tool-вызова: защита от зависшего модуля. QCP-модули — наши (не relay),
    /// поэтому таймаут короче MCP (1860 с): 300 с покрывает длинный build/render с запасом.
    /// </summary>
    private static readonly TimeSpan ToolCallTimeout = TimeSpan.FromSeconds(300);

    /// <summary>All connected clients, keyed by module name.</summary>
    public IReadOnlyDictionary<string, QcpClient> Clients
    {
        get { lock (_lock) return new Dictionary<string, QcpClient>(_clients); }
    }

    /// <summary>
    /// Имена настроенных модулей (источник конфигов). Для регистратора тулов: чистить
    /// префиксы и отключённых модулей — иначе их тулы остаются в реестре вися мёртвым.
    /// </summary>
    public IReadOnlyList<string> GetConfiguredNames()
    {
        try { return _moduleSource().Select(c => c.Name).ToList(); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>
    /// Connect to all enabled QCP modules from settings.
    /// Failures are logged but don't prevent other modules from connecting.
    /// </summary>
    public async Task ConnectAllAsync(CancellationToken ct = default)
    {
        foreach (var config in _moduleSource().Where(s => s.Enabled))
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            StartupTrace.Log($"QCP connect: '{config.Name}' begin");
            try
            {
                await ConnectAsync(config, ct);
                StartupTrace.Log($"QCP connect: '{config.Name}' done ({sw.ElapsedMilliseconds}ms)");
            }
            catch (Exception ex)
            {
                StartupTrace.Log($"QCP connect: '{config.Name}' FAILED ({sw.ElapsedMilliseconds}ms): {ex.Message}");
                AnnouncementBoard.Push("qcp:" + config.Name, "не подключился на старте: " + ex.Message);
                try
                {
                    var logPath = Path.Combine(QwenPlayground.Core.SelfBuild.SelfBuildPaths.WorkspaceRoot, "logs", "qcp_errors.log");
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                    System.IO.File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss}] {config.Name}: {ex}\n");
                }
                catch { }
            }
        }

        // Auto-restart — opt-in per module (QcpServerConfig.AutoRestart, default false).
        // Reading settings each tick means disabling the flag stops resurrection.
        StartSupervisor();
    }

    /// <summary>
    /// Connect to a single QCP module by config. Живой клиент — вернуть; мёртв — dispose
    /// и переподключить. Параллельные вызовы для одного модуля ждут одного коннекта.
    /// </summary>
    public async Task<QcpClient> ConnectAsync(QcpServerConfig config, CancellationToken ct = default)
    {
        // Явное подключение снимает «ручной стоп» (qcp_reload / UI / supervisor).
        lock (_lock) _stoppedManually.Remove(config.Name);

        Task<QcpClient> shared;
        bool isCreator;
        lock (_lock)
        {
            if (_clients.TryGetValue(config.Name, out var existing) && existing.IsUsable)
                return existing;
            if (_connecting.TryGetValue(config.Name, out var inFlight))
            {
                shared = inFlight;
                isCreator = false;
            }
            else
            {
                shared = ConnectCoreAsync(config, ct);
                _connecting[config.Name] = shared;
                isCreator = true;
            }
        }
        try
        {
            return await shared;
        }
        finally
        {
            if (isCreator)
                lock (_lock) _connecting.Remove(config.Name);
        }
    }

    private async Task<QcpClient> ConnectCoreAsync(QcpServerConfig config, CancellationToken ct)
    {
        // Имя модуля не может содержать '_': namespaced-тул {module}_{tool} парсится по
        // ПЕРВОМУ подчёркиванию (то же ограничение, что в MCP) — '_' в имени сломал бы
        // роутинг тулов. Явная ошибка на коннекте, а не тихий брак.
        if (config.Name.Contains('_'))
            throw new QcpException(-1,
                $"QCP module name '{config.Name}' must not contain '_' (namespaced tools are " +
                $"{config.Name}_{{tool}} and are parsed at the first underscore). Use a different name.");

        // Мёртвый существующий клиент — освободить.
        QcpClient? dead = null;
        lock (_lock)
        {
            if (_clients.TryGetValue(config.Name, out var existing) && !existing.IsUsable)
            {
                dead = existing;
                _clients.Remove(config.Name);
            }
        }
        if (dead is not null)
        {
            try { await dead.DisposeAsync(); } catch { }
        }

        var client = new QcpClient(config);
        await client.InitializeAsync(ct);

        // Подписка на события (wake-роутинг): каждый НОВЫЙ клиент (первый коннект и
        // переподключение) подписывается — иначе после авто-рестарта события потеряны.
        QcpService.SubscribeEvents(client);

        lock (_lock)
        {
            _clients[config.Name] = client;
        }
        return client;
    }

    // Auto-restart — opt-in per module (AutoRestart, default false), см. supervisor ниже.
    // Без флага модуль, умерший/отключённый вручную, остаётся отключённым до qcp_reload.

    /// <summary>Disconnect a module by name.</summary>
    public async Task DisconnectAsync(string name)
    {
        QcpClient? client;
        lock (_lock)
        {
            // Ручное отключение: supervisor не должен «воскрешать» модуль, пока его
            // явно не подключат снова (ConnectAsync). Это ровно тот случай разработки:
            // агент гасит модуль для ребилда — авто-рестарт не должен мешать.
            _stoppedManually.Add(name);
            if (!_clients.TryGetValue(name, out client)) return;
            _clients.Remove(name);
        }
        if (client is not null)
            await client.DisposeAsync();
    }

    /// <summary>Disconnect all modules (shutdown: supervisor остановлен первым).</summary>
    public async Task DisconnectAllAsync()
    {
        await StopSupervisorAsync();
        List<QcpClient> toDispose;
        lock (_lock)
        {
            toDispose = _clients.Values.ToList();
            _clients.Clear();
        }
        foreach (var client in toDispose)
            await client.DisposeAsync();
    }

    // ── Auto-restart (opt-in) ──

    /// <summary>
    /// Запустить фоновый supervisor авто-рестарта (идемпотентно). Решение принимается на
    /// каждом тике по свежим настройкам: включённый модуль с <c>AutoRestart=true</c>, не
    /// отключённый вручную и без живого транспорта — переподключается (с backoff).
    /// </summary>
    internal void StartSupervisor()
    {
        lock (_lock)
        {
            if (_supervisorTask is { IsCompleted: false })
                return;
            _supervisorCts = new CancellationTokenSource();
            _supervisorTask = Task.Run(() => SupervisorLoopAsync(_supervisorCts.Token));
        }
    }

    /// <summary>Остановить supervisor (shutdown).</summary>
    internal async Task StopSupervisorAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_lock)
        {
            cts = _supervisorCts;
            task = _supervisorTask;
            _supervisorCts = null;
            _supervisorTask = null;
        }
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }
        // CTS не освобождаем: задача могла ещё использовать токен; это одноразовый объект.
    }

    private async Task SupervisorLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(SupervisorInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }

            try { await RunSupervisorTickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                DiagnosticsLog.Log($"QCP supervisor: tick failed: {ex.Message}");
            }
        }
    }

    /// <summary>Один тик supervisor (internal — тесты вызывают напрямую).</summary>
    internal async Task RunSupervisorTickAsync(CancellationToken ct = default)
    {
        foreach (var config in _moduleSource().Where(m => m.Enabled && m.AutoRestart))
        {
            bool skip;
            lock (_lock)
            {
                skip = _stoppedManually.Contains(config.Name) ||
                       _connecting.ContainsKey(config.Name) ||
                       (_clients.TryGetValue(config.Name, out var client) && client.IsUsable) ||
                       (_nextRestartAttempt.TryGetValue(config.Name, out var next) && DateTime.UtcNow < next);
            }
            if (skip) continue;

            try
            {
                await ConnectAsync(config, ct).ConfigureAwait(false);
                lock (_lock) _nextRestartAttempt.Remove(config.Name);
                DiagnosticsLog.Log($"QCP supervisor: '{config.Name}' reconnected (auto-restart)");
                AnnouncementBoard.Push("qcp:" + config.Name, "переподключён (auto-restart)");
                // Capabilities/набор тулов могли измениться — пусть UI перерегистрирует.
                QcpService.ReRegisterTools?.Invoke();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lock (_lock) _nextRestartAttempt[config.Name] = DateTime.UtcNow + RestartBackoff;
                DiagnosticsLog.Log($"QCP supervisor: '{config.Name}' reconnect failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Get all tools from all connected modules, with namespaced names: {module}_{tool}.
    /// </summary>
    public List<(string NamespacedName, QcpToolInfo Tool, string ModuleName)> GetAllTools()
    {
        var result = new List<(string, QcpToolInfo, string)>();
        lock (_lock)
        {
            foreach (var (moduleName, client) in _clients)
            {
                if (client.Capabilities is null) continue;
                foreach (var tool in client.Capabilities.Tools)
                {
                    var namespaced = $"{moduleName}_{tool.Name}";
                    result.Add((namespaced, tool, moduleName));
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Call a tool by its namespaced name ({module}_{tool}). Мёртвый/отключённый модуль —
    /// явная ошибка (авто-рестарт, если включён, делает supervisor; qcp_reload — вручную).
    /// </summary>
    public async Task<QcpResponse> CallToolAsync(string toolName, JsonNode? payload, CancellationToken ct = default)
    {
        var underscoreIdx = toolName.IndexOf('_');
        if (underscoreIdx <= 0 || underscoreIdx == toolName.Length - 1)
            throw new ArgumentException($"Invalid QCP tool name: {toolName}. Expected format: {{module}}_{{tool}}");

        var moduleName = toolName[..underscoreIdx];
        var qcpToolName = toolName[(underscoreIdx + 1)..];

        var client = await GetConnectedAsync(moduleName, ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ToolCallTimeout);
        try
        {
            return await client.CallToolAsync(qcpToolName, payload, timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeoutCts.IsCancellationRequested)
        {
            throw new QcpException(-1,
                $"QCP tool call '{toolName}' timed out after {ToolCallTimeout.TotalSeconds:F0}s (module may be hung)");
        }
    }

    private async Task<QcpClient> GetConnectedAsync(string moduleName, CancellationToken ct)
    {
        QcpClient? client;
        lock (_lock)
        {
            client = _clients.TryGetValue(moduleName, out var c) ? c : null;
        }
        if (client is not null && client.IsUsable)
            return client;

        // Авто-рестарт (если включён) делает supervisor; в синхронном вызове тула —
        // честная ошибка. Use qcp_reload to (re)connect.
        throw new QcpException(-1,
            $"QCP module '{moduleName}' is not connected (lazy-reconnect is disabled; auto-restart " +
            $"is opt-in and may be off/manually suppressed). Use qcp_reload to (re)connect it.");
    }
}
