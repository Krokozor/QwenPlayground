using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Qcp.Shared;
using QwenPlayground.Core.Crash;
using QwenPlayground.Core.MetaInfo;
using QwenPlayground.Core.SelfBuild;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// QCP-клиент (docs/QCP.md). QCP — внутренний специализированный протокол харнесса
/// для *наших* модулей (в отличие от MCP — для сторонних). length-prefixed кадры на
/// stdio, envelope, 0..N бинарных фреймов, events (wake), ambient state.
///
/// Архитектура (паттерн McpClient):
/// - stdio-процесс модуля, запуск/kill; авто-рестарт — опционально в
///   <see cref="QcpServerManager"/> (по умолчанию выключен).
/// - stderr-насос: полный захват в logs/qcp/&lt;name&gt;.stderr.log + хвост в памяти
///   («ничего не глотать молча»).
/// - Фоновый read-loop (event pump): непрерывно читает кадры и диспатчит:
///   response → завершает pending-запрос; event → EventReceived; state → StateLine;
///   capabilities → handshake.
/// - Бинарные фреймы (0..N) собираются по binary_refs (буфер на случай раннего BIN).
///
/// Wake-роутинг (event → Heartbeat.Wake) и shelf-регистрация — Phase 4.2; здесь
/// клиент только *даёт* события (EventReceived) и состояние (StateLine).
/// </summary>
public sealed class QcpClient : IAsyncDisposable
{
    private const int StderrTailBudget = 8192;
    private const long StderrLogMaxBytes = 1024 * 1024;

    /// <summary>
    /// Таймаут хендшейка — общий протокольный констант (Qcp/shared/QcpProtocolLimits.cs).
    /// Инвариант: токен-гейтнутый модуль должен отваливаться от молчаливого пира ДО этого
    /// таймаута (ModuleAuthTimeoutSeconds &lt; HarnessHandshakeTimeoutSeconds), чтобы его
    /// auth-error кадр успел прийти. Пиннится тестами на обеих сторонах.
    /// </summary>
    private static readonly TimeSpan HandshakeTimeout =
        TimeSpan.FromSeconds(QcpProtocolLimits.HarnessHandshakeTimeoutSeconds);

    /// <summary>
    /// Сколько ждать BIN-кадры, на которые ссылается envelope. Read-loop при этом НЕ
    /// блокируется: ответ завершается по приходу всех кадров или таймауту (с потерей).
    /// Общий протокольный констант (см. HandshakeTimeout).
    /// </summary>
    private static readonly TimeSpan BinaryWaitTimeout =
        TimeSpan.FromSeconds(QcpProtocolLimits.HarnessBinaryWaitTimeoutSeconds);

    /// <summary>Максимум «ранних» BIN-кадров в буфере (защита от утечки при чужих id).</summary>
    private const int BinaryBufferLimit = 64;

    private readonly QcpServerConfig _config;
    private Process? _process;
    private TcpClient? _tcp;
    private ClientWebSocket? _ws;
    private Stream? _stdout;
    private Stream? _stdin;
    private Task? _stderrPump;
    private Task? _readLoop;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _stderrTailLock = new();
    private readonly Queue<string> _stderrTail = new();
    private int _stderrTailBytes;
    private int _stderrLines;
    private string? _stderrLogPath;
    private int _skippedNoted;
    private int _protocolErrorNoted;
    private int _shutdown;
    private bool _shutdownInitiated;
    private int _nextId = 1;

    // Pending-запросы: id request → TCS. Read-loop завершает по ref (сразу или после BIN).
    private readonly ConcurrentDictionary<string, TaskCompletionSource<QcpResponse>> _pending = new();

    // Сборка бинарных фреймов по binary_refs. Read-loop не блокируется на ожидании BIN:
    // кадры докладываются в ожидающую сборку по мере прихода (или по таймауту).
    private readonly object _binLock = new();
    private readonly Dictionary<string, PendingBinaries> _binWaiters = new(StringComparer.Ordinal);
    // «Ранние» BIN-кадры (пришли до своего envelope): id → frame.
    private readonly Dictionary<string, QcpBinaryFrame> _binaryBuffer = new(StringComparer.Ordinal);

    // Запись кадров сериализована: request из потока tool-вызова и response на reverse
    // query из read-loop не должны перемешать заголовок/тело одного кадра.
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private TaskCompletionSource<QcpCapabilities>? _capsTcs;

    /// <summary>Capabilities модуля (приходят при коннекте; null до handshake).</summary>
    public QcpCapabilities? Capabilities { get; private set; }

    /// <summary>Текущая ambient-строка состояния модуля (docs/QCP.md §7). null — не присылали.</summary>
    public string? StateLine { get; private set; }

    /// <summary>Имя модуля (из capabilities, иначе из конфига).</summary>
    public string Name => Capabilities?.Name is { Length: > 0 } n ? n : _config.Name;

    /// <summary>Подключён (handshake завершён, процесс жив).</summary>
    public bool IsConnected { get; private set; }

    /// <summary>Транспорт жив: процесс не завершился (stdio) или TCP-сокет открыт.</summary>
    public bool IsTransportAlive
    {
        get
        {
            if (_ws is { } w)
            {
                try { return w.State == WebSocketState.Open; }
                catch { return false; }
            }
            if (_tcp is { } t)
            {
                // Connected — устаревший флаг (последняя IO-операция), но Combined с
                // read-loop (он падает на мёртвом сокете → IsConnected=false) достаточно.
                try { return t.Connected; }
                catch { return false; }
            }
            if (_process is null) return false;
            try { return !_process.HasExited; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Клиент пригоден для работы: handshake прошёл и read-loop не умер. Процесс может
    /// быть жив, но с закрытым stdout (read-loop упал) — такой клиент бесполезен:
    /// переподключаем/убиваем, а не отдаём в tool-вызов.
    /// </summary>
    public bool IsUsable => IsConnected && IsTransportAlive;

    /// <summary>Событие модуля (docs/QCP.md §6). Phase 4.2 подключит wake-роутинг сюда.</summary>
    public event Action<QcpEvent>? EventReceived;

    /// <summary>
    /// Reverse query (docs/QCP.md §12): модуль спрашивает состояние harness'а
    /// (chat.status / chat.focused / chat.list). Делегат (name, payload) → response payload.
    /// null — harness не зарегистрировал handler (query отвечается ошибкой).
    /// </summary>
    public Func<string, JsonNode?, Task<JsonNode?>>? QueryHandler;

    /// <summary>Сколько строк модуль написал в stderr с момента подключения.</summary>
    public int StderrLineCount => Volatile.Read(ref _stderrLines);

    /// <summary>Путь к полному stderr-логу (null, пока не запущен процесс).</summary>
    public string? StderrLogPath => _stderrLogPath;

    public QcpClient(QcpServerConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Подключиться: запустить процесс, поднять stderr-насос и read-loop, дождаться
    /// capabilities (handshake). Таймаут 15 с. Любой сбой — процесс не остаётся.
    /// Клиент одноразовый: после ShutdownAsync/сбоя создаётся новый (менеджер так и делает).
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (IsTcpConfig)
            await StartTcpAsync(ct);
        else if (IsWsConfig)
            await StartWsAsync(ct);
        else
        {
            StartProcess();
            // Auth (R6a): если в конфиге задан Token — отправляем его до прихода capabilities.
            if (!string.IsNullOrEmpty(_config.Token))
                await SendAuthFrameAsync(ct);
        }
        try
        {
            _capsTcs = new TaskCompletionSource<QcpCapabilities>(TaskCreationOptions.RunContinuationsAsynchronously);
            _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token));

            using var timeoutCts = new CancellationTokenSource(HandshakeTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
            try
            {
                Capabilities = await _capsTcs.Task.WaitAsync(HandshakeTimeout, linked.Token);
            }
            catch (TimeoutException)
            {
                throw new QcpException(-1, $"QCP handshake timeout (15s). {ProcessDiagnostics()}");
            }

            IsConnected = true;
            DiagnosticsLog.Log($"QCP '{Name}': connected (v{Capabilities.Version}, {Capabilities.Tools.Count} tools, {Capabilities.Events.Count} events)");
        }
        finally
        {
            if (Capabilities is null)
                await ShutdownAsync();
        }
    }

    /// <summary>
    /// Вызвать tool модуля. Возвращает response (envelope + 0..N бинарных фреймов).
    /// </summary>
    public async Task<QcpResponse> CallToolAsync(string toolName, JsonNode? payload, CancellationToken ct = default)
    {
        if (!IsConnected || _stdin is null)
            throw new QcpException(-1, $"QCP client '{Name}' not connected");

        var id = "req-" + Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<QcpResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        DiagnosticsLog.Log($"QCP '{Name}': {toolName} begin");
        var sw = Stopwatch.StartNew();
        try
        {
            var env = new QcpEnvelope
            {
                Id = id,
                Type = "request",
                Name = toolName,
                Chat = _config.ChatGuid,
                Payload = payload
            };
            await WriteFrameAsync(env, null, ct);
            var response = await tcs.Task.WaitAsync(ct);
            DiagnosticsLog.Log($"QCP '{Name}': {toolName} done ({sw.ElapsedMilliseconds}ms, {response.Binaries.Count} bin)");
            return response;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    // ── Запись ──

    /// <summary>Пишет JSON-кадр (envelope) + прикреплённые BIN-кадры в stdout модуля.</summary>
    private async Task WriteFrameAsync(QcpEnvelope env, IReadOnlyList<QcpBinaryFrame>? bins, CancellationToken ct)
    {
        // Сериализация записи: заголовок и payload одного кадра не должны перемешаться
        // с кадром из другого потока (reverse query пишется из read-loop).
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_stdin is null)
                throw new QcpException(-1, "transport not connected");
            if (_process is { } p && p.HasExited)
                throw new QcpException(-1, $"stdio process not running (exited={p.HasExited}, code={p.ExitCode})");
            if (_ws is { } w && w.State != WebSocketState.Open)
                throw new QcpException(-1, "WebSocket connection closed");
            if (_tcp is { } t && !t.Connected)
                throw new QcpException(-1, "TCP connection closed");

            var stream = _stdin;
            await Task.Run(() =>
            {
                QcpFrame.WriteJson(stream, env);
                if (bins is not null)
                {
                    foreach (var b in bins)
                        QcpFrame.WriteBin(stream, b.Id, b.MimeTag, b.Data);
                }
                stream.Flush();
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // ── Read-loop (event pump) ──

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        var stream = _stdout;
        if (stream is null) return;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                QcpFrame.Frame? frame;
                try
                {
                    frame = await QcpFrame.ReadFrameAsync(stream, ct);
                }
                catch (QcpProtocolException ex)
                {
                    LogProtocolError(ex.Message);
                    // «Stream closed mid-frame» / отрицательная длина — поток рассинхронизирован
                    // или закрыт: дальше читать нельзя. Неизвестный kind / битый BIN — payload
                    // уже дочитан, кадр можно пропустить и продолжать.
                    if (ex.Message.StartsWith("Stream closed", StringComparison.Ordinal) ||
                        ex.Message.StartsWith("Invalid frame length", StringComparison.Ordinal) ||
                        ex.Message.StartsWith("Frame too large", StringComparison.Ordinal))
                        break;
                    continue;
                }
                if (frame is null)
                    break; // EOF — процесс ушёл

                try
                {
                    await DispatchAsync(frame, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // Одно плохое сообщение не убивает соединение: чужой payload не должен
                    // ронять весь модуль (docs/QCP.md §11 — «ничего не глотать молча»).
                    LogSkipped($"ошибка обработки кадра: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // нормальное завершение
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"QCP '{Name}': read loop error: {ex.Message}");
        }
        finally
        {
            // EOF / ошибка: соединение мертво. Фейлим все pending-запросы.
            IsConnected = false;
            FailPending("QCP connection closed");
            // TCP/WS: смерть соединения видна только здесь (stderr-насоса нет — он для stdio).
            // «Ничего не глотать молча»: анонс на доску, как у умершего stdio-процесса.
            if ((_tcp is not null || _ws is not null) && !_shutdownInitiated)
                AnnouncementBoard.Push("qcp:" + Name, "соединение с модулем потеряно");
        }
    }

    /// <summary>
    /// Диспатчит кадр: BIN → ожидающая сборка/буфер; JSON → по типу
    /// (capabilities/response/event/state/query). Ответ с binary_refs завершается по
    /// приходу всех BIN (или таймауту), не блокируя read-loop.
    /// </summary>
    private async Task DispatchAsync(QcpFrame.Frame frame, CancellationToken ct)
    {
        if (frame.Kind == QcpFrame.KindBin)
        {
            OnBinaryFrame(frame.Bin!);
            return;
        }

        var env = frame.Envelope;
        if (env is null)
        {
            LogSkipped("JSON-кадр без envelope (не объект / битый JSON)");
            return;
        }

        switch (env.Type)
        {
            case "capabilities":
                Capabilities = ParseCapabilities(env);
                _capsTcs?.TrySetResult(Capabilities);
                break;

            case "response":
                if (env.Ref is null || !_pending.TryRemove(env.Ref, out var tcs))
                {
                    LogSkipped($"response ref={env.Ref} без pending-запроса");
                    break;
                }
                var resp = new QcpResponse { Envelope = env };
                // onComplete передаётся в RegisterBinaryWait и присваивается сборке ДО
                // запуска таймаута: иначе гонка — таймаут мог сработать между возвратом
                // RegisterBinaryWait и присвоением Complete, CompleteOnce отработал бы с
                // null-колбэком, и TCS остался бы незаполненным (тул висел бы до общего
                // таймаута). При respWait is null колбэк не используется — сетим результат
                // сразу.
                var respWait = RegisterBinaryWait(env, resp.Binaries, () => tcs.TrySetResult(resp));
                if (respWait is null)
                    tcs.TrySetResult(resp);
                break;

            case "event":
                var qev = new QcpEvent { Envelope = env };
                var evtWait = RegisterBinaryWait(env, qev.Binaries, () => EventReceived?.Invoke(qev));
                if (evtWait is null)
                    EventReceived?.Invoke(qev);
                break;

            case "state":
                if (QcpJson.Str(env.Payload?["line"]) is { } line)
                    StateLine = line;
                else
                    LogSkipped("state без строкового payload.line");
                break;

            case "query":
                // Reverse query (docs/QCP.md §12): модуль спрашивает состояние harness'а.
                await HandleQueryAsync(env, ct);
                break;

            case "error":
                // Ошибка модуля (R6a auth — отказ в хендшейке и т.п.). Если хендшейк ещё не
                // завершён — фейлим его с сообщением модуля (иначе агент ждал бы 15-секундного
                // таймаута вместо внятной причины).
                var errMsg = QcpJson.Str(env.Payload?["message"]) ?? QcpJson.Str(env.Payload?["text"]) ?? "unknown module error";
                if (_capsTcs is { } capsTcs && !capsTcs.Task.IsCompleted)
                    capsTcs.TrySetException(new QcpException(-1, $"QCP '{Name}' refused connection: {errMsg}"));
                else
                    LogSkipped($"error from module: {errMsg}");
                break;

            default:
                LogSkipped($"неизвестный type={env.Type}");
                break;
        }
    }

    /// <summary>
    /// Reverse query: модуль → harness. Вызывает QueryHandler (name, payload) → payload,
    /// отвечает <c>response</c> (ref = id query). Ошибка handler'а / отсутствие handler'а —
    /// response с <c>error</c> (модуль не виснет).
    /// </summary>
    private async Task HandleQueryAsync(QcpEnvelope query, CancellationToken ct)
    {
        var name = query.Name ?? "";
        DiagnosticsLog.Log($"QCP '{Name}': query '{name}' from module");

        JsonNode? payload;
        if (QueryHandler is null)
        {
            payload = new JsonObject { ["error"] = "harness has no query handler" };
        }
        else
        {
            try
            {
                payload = await QueryHandler(name, query.Payload);
            }
            catch (Exception ex)
            {
                payload = new JsonObject { ["error"] = ex.Message };
            }
        }

        var resp = new QcpEnvelope
        {
            Id = "resp-" + Interlocked.Increment(ref _nextId),
            Type = "response",
            Ref = query.Id,
            Name = name,
            Payload = payload
        };
        try
        {
            await WriteFrameAsync(resp, null, ct);
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"QCP '{Name}': failed to respond to query '{name}': {ex.Message}");
        }
    }

    // ── Бинарные фреймы ──

    /// <summary>
    /// Ожидающая сборка BIN-кадров одного envelope. <see cref="CompleteOnce"/> вызывается
    /// ровно один раз: когда пришли все refs, либо по таймауту (частичный набор).
    /// </summary>
    private sealed class PendingBinaries
    {
        public required string EnvelopeId { get; init; }
        public required HashSet<string> Remaining { get; init; }
        public required Action<QcpBinaryFrame> Add { get; init; }
        public Action? Complete { get; set; }
        private int _completed;

        public void CompleteOnce()
        {
            if (Interlocked.Exchange(ref _completed, 1) == 0)
                Complete?.Invoke();
        }
    }

    /// <summary>
    /// Начинает сборку бинарей для envelope (docs/QCP.md §4.2): забирает уже пришедшие
    /// («ранние») кадры из буфера, остальные регистрирует в ожидании. null — все на месте.
    /// Read-loop не блокируется: BIN докладываются по мере прихода.
    /// </summary>
    private PendingBinaries? RegisterBinaryWait(QcpEnvelope env, List<QcpBinaryFrame> target, Action onComplete)
    {
        if (env.BinaryRefs.Count == 0)
            return null;

        PendingBinaries pending;
        lock (_binLock)
        {
            var remaining = new HashSet<string>(StringComparer.Ordinal);
            foreach (var id in env.BinaryRefs)
            {
                if (remaining.Contains(id))
                    continue; // дубликат ref
                if (_binaryBuffer.Remove(id, out var bin))
                    target.Add(bin);
                else
                    remaining.Add(id);
            }

            if (remaining.Count == 0)
                return null;

            pending = new PendingBinaries
            {
                EnvelopeId = env.Id,
                Remaining = remaining,
                Add = bin => target.Add(bin),
                // Complete присваивается ЗДЕСЬ, до запуска таймаута (см. DispatchAsync):
                // иначе гонка «таймаут сработал до присвоения колбэка» → CompleteOnce с
                // null → TCS незаполнен.
                Complete = onComplete
            };
            foreach (var id in remaining)
                _binWaiters[id] = pending;
        }

        _ = CompleteBinariesAfterTimeoutAsync(pending);
        return pending;
    }

    /// <summary>
    /// BIN-кадр: отдать ожидающей сборке (по id) или буферизовать — он пришёл раньше
    /// своего envelope. Порядок на потоке не важен (привязка по id, docs/QCP.md §4.2).
    /// </summary>
    private void OnBinaryFrame(QcpBinaryFrame bin)
    {
        PendingBinaries? completed = null;
        lock (_binLock)
        {
            if (_binWaiters.Remove(bin.Id, out var pending))
            {
                pending.Remaining.Remove(bin.Id);
                pending.Add(bin);
                if (pending.Remaining.Count == 0)
                {
                    RemoveWaitersLocked(pending);
                    completed = pending;
                }
            }
            else
            {
                _binaryBuffer[bin.Id] = bin;
                TrimBinaryBufferLocked();
            }
        }
        completed?.CompleteOnce();
    }

    /// <summary>
    /// Таймаут ожидания BIN: завершает сборку с тем, что пришло, и пишет диагностику.
    /// Без этого «потерянный» BIN вешал бы tool-вызов до общего таймаута (300 с) и
    /// блокировал read-loop (старая реализация читала кадры прямо в диспатче).
    /// </summary>
    private async Task CompleteBinariesAfterTimeoutAsync(PendingBinaries pending)
    {
        try
        {
            await Task.Delay(BinaryWaitTimeout, _cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // клиент закрывается
        }

        bool incomplete;
        lock (_binLock)
        {
            incomplete = pending.Remaining.Count > 0;
            if (incomplete)
                RemoveWaitersLocked(pending);
        }
        if (!incomplete)
            return;

        DiagnosticsLog.Log($"QCP '{Name}': binaries [{string.Join(", ", pending.Remaining)}] for " +
                           $"'{pending.EnvelopeId}' not received in {BinaryWaitTimeout.TotalSeconds:F0}s — continuing without them");
        pending.CompleteOnce();
    }

    private void RemoveWaitersLocked(PendingBinaries pending)
    {
        foreach (var id in pending.Remaining)
        {
            if (_binWaiters.TryGetValue(id, out var other) && ReferenceEquals(other, pending))
                _binWaiters.Remove(id);
        }
    }

    private void TrimBinaryBufferLocked()
    {
        if (_binaryBuffer.Count <= BinaryBufferLimit) return;
        var excess = _binaryBuffer.Count - BinaryBufferLimit;
        foreach (var key in _binaryBuffer.Keys.Take(excess).ToList())
            _binaryBuffer.Remove(key);
    }

    private void FailPending(string reason)
    {
        foreach (var (id, tcs) in _pending)
        {
            if (_pending.TryRemove(id, out var removed))
                removed.TrySetException(new QcpException(-1, reason));
        }
    }

    // ── Capabilities ──

    private static QcpCapabilities ParseCapabilities(QcpEnvelope env)
    {
        var p = env.Payload;
        var caps = new QcpCapabilities
        {
            Name = QcpJson.Str(p?["name"]) ?? string.Empty,
            Version = QcpJson.Str(p?["version"]) ?? string.Empty
        };
        if (p?["tools"] is JsonArray tools)
        {
            foreach (var t in tools)
            {
                if (t is not JsonObject to) continue;
                caps.Tools.Add(new QcpToolInfo
                {
                    Name = QcpJson.Str(to["name"]) ?? "",
                    Description = QcpJson.Str(to["description"]) ?? "",
                    Input = to["input"]
                });
            }
        }
        if (p?["events"] is JsonArray events)
        {
            foreach (var e in events)
            {
                if (e is not JsonObject eo) continue;
                caps.Events.Add(new QcpEventInfo
                {
                    Name = QcpJson.Str(eo["name"]) ?? "",
                    Wake = QcpJson.Bool(eo["wake"]),
                    Description = QcpJson.Str(eo["description"]) ?? ""
                });
            }
        }
        if (p?["state"] is JsonObject so)
        {
            caps.State = new QcpStateInfo
            {
                Branchable = QcpJson.Bool(so["branchable"]),
                Snapshots = QcpJson.Bool(so["snapshots"]),
                MaxObjects = QcpJson.Int(so["max_objects"])
            };
        }
        if (p?["shelf"] is JsonObject sho)
        {
            caps.Shelf = new QcpShelfInfo
            {
                Short = QcpJson.Str(sho["short"]) ?? "",
                Long = QcpJson.Str(sho["long"]) ?? ""
            };
        }
        return caps;
    }

    // ── Процесс ──

    /// <summary>TCP-транспорт (config.Url = tcp://host:port): харнесс — клиент, модуль слушает.</summary>
    private bool IsTcpConfig => _config.Url.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase);

    /// <summary>WS-транспорт (config.Url = ws(s)://host[:port]): харнесс — клиент (ClientWebSocket),
    /// модуль слушает. Нужен для Cloudflare quick tunnel (R6b): туннель говорит HTTP/WS, не сырой TCP.</summary>
    private bool IsWsConfig =>
        _config.Url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
        _config.Url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase);

    private async Task StartTcpAsync(CancellationToken ct)
    {
        if (!TryParseTcpUrl(_config.Url, out var host, out var port))
            throw new QcpException(-1, $"Invalid QCP URL '{_config.Url}' (expected tcp://host:port)");

        var tcp = new TcpClient { NoDelay = true }; // мелкие кадры request/response — латентность важнее Nagle
        try
        {
            await tcp.ConnectAsync(host, port, ct);
        }
        catch (Exception ex)
        {
            tcp.Dispose();
            throw new QcpException(-1, $"TCP connect to {_config.Url} failed: {ex.Message}");
        }
        _tcp = tcp;
        // Сокет full-duplex: один поток на чтение и запись.
        var stream = tcp.GetStream();
        _stdin = stream;
        _stdout = stream;
        DiagnosticsLog.Log($"QCP '{Name}': TCP transport connected ({_config.Url})");

        // Auth (R6a): если в конфиге задан Token — отправляем auth-кадр до capabilities.
        if (!string.IsNullOrEmpty(_config.Token))
            await SendAuthFrameAsync(ct);
    }

    /// <summary>
    /// WS-транспорт (config.Url = ws(s)://host[:port]): открывает ClientWebSocket и заворачивает
    /// его в WsStream (WebSocket→Stream), чтобы существующий фрейм-слой (QcpFrame) работал без
    /// изменений. Путь для Cloudflare quick tunnel (R6b): туннель прокидывает публичный
    /// wss://URL на локальный WS-порт модуля.
    /// </summary>
    private async Task StartWsAsync(CancellationToken ct)
    {
        if (!TryParseWsUrl(_config.Url, out var uri))
            throw new QcpException(-1, $"Invalid QCP URL '{_config.Url}' (expected ws(s)://host[:port])");

        var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(uri, ct);
        }
        catch (Exception ex)
        {
            ws.Dispose();
            throw new QcpException(-1, $"WS connect to {_config.Url} failed: {ex.Message}");
        }
        _ws = ws;
        // WsStream буферизует запись и шлёт кадр одним WS-сообщением на Flush (см. QcpClient.WriteFrameAsync).
        var stream = new WsStream(ws);
        _stdin = stream;
        _stdout = stream;
        DiagnosticsLog.Log($"QCP '{Name}': WS transport connected ({_config.Url})");

        // Auth (R6a): если в конфиге задан Token — отправляем auth-кадр до capabilities.
        if (!string.IsNullOrEmpty(_config.Token))
            await SendAuthFrameAsync(ct);
    }

    /// <summary>Разбор ws(s)://host[:port] в Uri для ClientWebSocket (ws/wss — родные схемы).</summary>
    private static bool TryParseWsUrl(string url, out Uri uri)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == "ws" || u.Scheme == "wss"))
        {
            uri = u;
            return true;
        }
        uri = null!;
        return false;
    }

    /// <summary>
    /// Auth-кадр (R6a, qcp/docs/QCP.md §5.2): отправляется модулю сразу после коннекта, если
    /// в конфиге задан Token. Модуль с настроенным токеном сверит его до отправки capabilities
    /// (при несовпадении — error-кадр, и хендшейк фейлится быстро); модуль без токена
    /// auth-кадр не ожидает.
    /// </summary>
    private async Task SendAuthFrameAsync(CancellationToken ct)
    {
        var env = new QcpEnvelope
        {
            Id = "auth-1",
            Type = "auth",
            Payload = new JsonObject { ["token"] = _config.Token }
        };
        await WriteFrameAsync(env, null, ct);
        DiagnosticsLog.Log($"QCP '{Name}': auth frame sent (token configured)");
    }

    /// <summary>Разбор tcp://host:port (IPv6-литералы [::1]:port — да).</summary>
    private static bool TryParseTcpUrl(string url, out string host, out int port)
    {
        host = string.Empty;
        port = 0;
        if (!url.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
            return false;
        var rest = url["tcp://".Length..];
        var idx = rest.LastIndexOf(':');
        if (idx <= 0 || idx == rest.Length - 1)
            return false;
        host = rest[..idx];
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        return host.Length > 0
            && int.TryParse(rest[(idx + 1)..], out port)
            && port is > 0 and <= 65535;
    }

    private void StartProcess()
    {
        if (string.IsNullOrEmpty(_config.Command))
            throw new QcpException(-1, $"No command configured for QCP module '{_config.Name}'");

        var psi = new ProcessStartInfo
        {
            FileName = _config.Command,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in _config.Args)
            psi.ArgumentList.Add(arg);
        foreach (var (key, val) in _config.Env)
            psi.Environment[key] = val;

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new QcpException(-1, $"Failed to start process: {_config.Command}");

        _process = process;
        // Бинарный протокол — напрямую по BaseStream (не StreamReader).
        _stdin = process.StandardInput.BaseStream;
        _stdout = process.StandardOutput.BaseStream;

        // Насос stderr (как в MCP): без него сервер, написавший в stderr больше
        // пайп-буфера, блокируется на write и виснет.
        try
        {
            Directory.CreateDirectory(StderrLogDirectory);
            _stderrLogPath = Path.Combine(StderrLogDirectory, SanitizeFileName(_config.Name) + ".stderr.log");
            _stderrPump = Task.Run(() => PumpStderrAsync(process));
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Log($"QCP '{Name}': stderr pump failed to start: {ex.Message}");
        }
    }

    private static string StderrLogDirectory =>
        Path.Combine(SelfBuildPaths.WorkspaceRoot, "logs", "qcp");

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars);
        return result.Length == 0 ? "module" : result;
    }

    private async Task PumpStderrAsync(Process process)
    {
        try
        {
            if (_stderrLogPath is null) return;
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) is not null)
            {
                await AppendStderrLogAsync(line);
                OnStderrLine(line);
            }
        }
        catch
        {
            // Смерть процесса / закрытый поток — нормальный конец насоса.
        }

        if (IsConnected && !_shutdownInitiated)
        {
            int? code = null;
            try { if (process.HasExited) code = process.ExitCode; } catch { }
            DiagnosticsLog.Log($"QCP '{Name}': process exited during session" + (code is null ? "" : $" (code {code})"));
            AnnouncementBoard.Push("qcp:" + Name,
                "процесс модуля завершился во время сессии" + (code is null ? "" : $" (код {code})") +
                $" — stderr: {StderrLogPath}");
        }
    }

    private Task AppendStderrLogAsync(string line)
    {
        var path = _stderrLogPath;
        if (path is null) return Task.CompletedTask;
        return Task.Run(async () =>
        {
            try
            {
                long size = 0;
                try { size = new FileInfo(path).Length; } catch { }
                if (size > StderrLogMaxBytes)
                {
                    var rotated = path + ".1";
                    if (File.Exists(rotated)) File.Delete(rotated);
                    File.Move(path, rotated);
                }
                await File.AppendAllTextAsync(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {line}\n");
            }
            catch
            {
                // Запись лога best-effort.
            }
        });
    }

    private void OnStderrLine(string line)
    {
        Interlocked.Increment(ref _stderrLines);
        lock (_stderrTailLock)
        {
            _stderrTail.Enqueue(line);
            _stderrTailBytes += line.Length + 1;
            while (_stderrTailBytes > StderrTailBudget && _stderrTail.Count > 1)
            {
                _stderrTailBytes -= _stderrTail.Dequeue().Length + 1;
            }
        }
        DiagnosticsLog.Log($"QCP '{Name}': stderr: {Truncate(line, 200)}");
    }

    /// <summary>Хвост stderr для сообщений об ошибках.</summary>
    public string StderrTail(int maxChars = 500)
    {
        lock (_stderrTailLock)
        {
            var all = string.Join("\n", _stderrTail);
            return all.Length <= maxChars ? all : all[^maxChars..];
        }
    }

    private string ProcessDiagnostics()
    {
        var parts = new List<string>();
        if (_ws is { } w)
        {
            parts.Add($"ws {_config.Url} state={w.State}");
        }
        else if (_tcp is { } t)
        {
            bool connected;
            try { connected = t.Connected; }
            catch { connected = false; }
            parts.Add($"tcp {_config.Url} connected={connected}");
        }
        else if (_process is { } p)
        {
            bool exited;
            int? code = null;
            try
            {
                exited = p.HasExited;
                if (exited) code = p.ExitCode;
            }
            catch { exited = false; }
            parts.Add($"process exited={exited}" + (code is null ? "" : $" code={code}"));
        }
        else
        {
            parts.Add("no process");
        }
        int lines = StderrLineCount;
        var tail = StderrTail();
        if (lines > 0)
            parts.Add($"stderr ({lines} lines, last): {Truncate(tail, 500)}");
        if (_stderrLogPath is not null)
            parts.Add($"full stderr log: {_stderrLogPath}");
        return string.Join(" | ", parts);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[^max..];

    private void LogSkipped(string reason)
    {
        DiagnosticsLog.Log($"QCP '{Name}': skipped message: {reason}");
        if (Interlocked.Exchange(ref _skippedNoted, 1) == 0)
        {
            AnnouncementBoard.Push("qcp:" + Name, $"модуль шлёт неожиданные сообщения — детали в logs/diag-*.log");
        }
    }

    private void LogProtocolError(string message)
    {
        DiagnosticsLog.Log($"QCP '{Name}': protocol error: {message}");
        if (Interlocked.Exchange(ref _protocolErrorNoted, 1) == 0)
        {
            AnnouncementBoard.Push("qcp:" + Name, $"протокольная ошибка: {message} — stderr: {StderrLogPath}");
        }
    }

    // ── Завершение ──

    public async ValueTask DisposeAsync()
    {
        await ShutdownAsync();
    }

    private async Task ShutdownAsync()
    {
        // Повторный shutdown (DisposeAsync дважды / init-таймаут + dispose) — no-op:
        // иначе _cts.Cancel() на уже освобождённом CTS бросил бы ObjectDisposedException.
        if (Interlocked.Exchange(ref _shutdown, 1) != 0)
            return;

        _shutdownInitiated = true;
        try { _cts.Cancel(); } catch { /* best effort */ }
        FailPending("QCP client disposed");

        if (_ws is { } ws)
        {
            try { ws.Dispose(); } catch { /* best effort */ }
            _ws = null;
        }

        if (_tcp is { } tcp)
        {
            try { tcp.Close(); } catch { /* best effort */ }
            _tcp = null;
        }

        if (_process is { } p)
        {
            try
            {
                if (!p.HasExited)
                {
                    // Закрыть stdin (модуль увидит EOF) и дать уйти; не уйдёт — kill.
                    try { _stdin?.Close(); } catch { }
                    if (!p.WaitForExit(3000))
                        p.Kill(entireProcessTree: true);
                }
            }
            catch { /* best effort */ }
        }

        if (_readLoop is { } loop)
        {
            try { await loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }
        if (_stderrPump is { } pump)
        {
            try { await pump.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        }

        KillProcess();
        _stdin?.Dispose();
        _stdout?.Dispose();
        _stdin = null;
        _stdout = null;
        // _cts не освобождаем: на нём могут висеть таймауты сборки BIN (Task.Delay).
        IsConnected = false;
    }

    private void KillProcess()
    {
        if (_process is not null)
        {
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            try { _process.Dispose(); } catch { }
            _process = null;
        }
    }
}

/// <summary>Ошибка QCP-протокола / клиента.</summary>
public sealed class QcpException : Exception
{
    public int Code { get; }
    public QcpException(int code, string message) : base(message) => Code = code;
}
