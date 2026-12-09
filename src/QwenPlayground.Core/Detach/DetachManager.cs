using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QwenPlayground.Core.MetaInfo;

namespace QwenPlayground.Core.Detach;

/// <summary>
/// Реестр откреплённых процессов (решение владельца, 2026-11-19: процесс принадлежит
/// ЧАТУ, который его запустил). Экземпляр на сессию: логи — в &lt;sessionDir&gt;/detach/&lt;pid&gt;.log,
/// события выхода — в state-блок (IStateAnnouncer, метка "detach") и в wake этого чата,
/// когда он свободен (паттерн pigeon: busy — агент видит событие в state в процессе
/// работы; idle — отдельный wake-ход).
///
/// Wake-зависимости (isBusy/wake) регистрирует композиционный корень (Main) — как
/// PigeonSession.Register: main-окно перерегистрируется при переключении сессии; сессия
/// без окна никого не будит — события ждут в state-строке.
/// </summary>
public sealed class DetachManager
{
    /// <summary>Событие выхода, ещё не доставленное чату (видно в state, ждёт wake).</summary>
    public sealed record ExitEvent(int Pid, string Command, int ExitCode, DateTime StartedAt, DateTime ExitedAt, string LogPath);

    private sealed class Tracked
    {
        public required Process Process { get; init; }
        public required string Command { get; init; }
        public required string LogPath { get; init; }
        public required DateTime StartedAt { get; init; }
    }

    /// <summary>
    /// Персистентная запись о процессе (&lt;sessionDir&gt;/detach/processes.json): переживает
    /// ребилды/рестарты приложения. Alive=true до явной пометки смерти (Exited-событие или
    /// ленивая проверка живости); ExitCode давно умерших недоступен — null.
    /// </summary>
    private sealed class ProcessRecord
    {
        public int Pid { get; set; }
        public string Command { get; set; } = "";
        public DateTime StartedAt { get; set; }
        public string LogPath { get; set; } = "";
        public bool Alive { get; set; }
        public int? ExitCode { get; set; }
        public DateTime? ExitedAt { get; set; }
    }

    /// <summary>Кап недоставленных событий (у state-доски свой; старое отбрасывается).</summary>
    private const int MaxPendingExits = 5;

    /// <summary>Кап персистентных записей (логи на диске остаются; старое отбрасывается).</summary>
    private const int MaxRecords = 50;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>
    /// PTY-сессия (полка console): хэндлы PTY живут в памяти (после ребилда процесса
    /// можно читать лог и ждать exit, но печатать в него нельзя — чужой пайп не перехватить).
    /// ReadOffset — курсор pty_read: байты лога, уже отданные агенту.
    /// </summary>
    private sealed class PtyInfo
    {
        public required PtyProcess Pty { get; init; }
        public long ReadOffset { get; set; }
    }

    private readonly object _gate = new();
    private readonly List<Tracked> _tracked = new();
    private readonly List<ExitEvent> _pendingExits = new();
    private readonly List<ProcessRecord> _records = new();
    private readonly Dictionary<int, PtyInfo> _ptys = new();
    private bool _loaded;
    private DateTime _lastLivenessCheck = DateTime.MinValue;
    private Func<bool>? _isBusy;
    private Action<string>? _wake;

    public string SessionDir { get; }

    private string RecordsPath => Path.Combine(SessionDir, "detach", "processes.json");

    private DetachManager(string sessionDir) => SessionDir = sessionDir;

    // ── Per-session реестр (паттерн PigeonSession.Register) ────────────────────────────

    private static readonly Dictionary<string, DetachManager> ByDir = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Менеджер сессии, создавая при первом обращении (путь запуска из ShellTool).</summary>
    public static DetachManager For(string sessionDir)
    {
        var key = Path.GetFullPath(sessionDir);
        lock (ByDir)
        {
            if (!ByDir.TryGetValue(key, out var m))
            {
                ByDir[key] = m = new DetachManager(key);
            }
            return m;
        }
    }

    /// <summary>Существующий менеджер или null (без создания — для анонсера и pump).</summary>
    public static bool TryGet(string? sessionDir, out DetachManager manager)
    {
        lock (ByDir)
        {
            if (sessionDir is null || !ByDir.TryGetValue(Path.GetFullPath(sessionDir), out var m))
            {
                manager = null!;
                return false;
            }
            manager = m;
            return true;
        }
    }

    /// <summary>
    /// Зарегистрировать wake-зависимости сессии (isBusy/wake ЕЁ чата). Вызывается
    /// композиционным корнем при старте окна и при переключении main-сессии. Состояние
    /// менеджера (процессы, события) переживает перерегистрацию.
    /// </summary>
    public static void Register(string sessionDir, Func<bool> isBusy, Action<string> wake)
    {
        var m = For(sessionDir);
        lock (m._gate)
        {
            m._isBusy = isBusy;
            m._wake = wake;
        }
    }

    /// <summary>Снять wake-зависимости (окно закрыто / сессия переключена). Состояние живёт: события ждут.</summary>
    public static void Unregister(string sessionDir)
    {
        if (TryGet(sessionDir, out var m))
        {
            lock (m._gate)
            {
                m._isBusy = null;
                m._wake = null;
            }
        }
    }

    /// <summary>Удалить менеджер целиком (только тесты).</summary>
    internal static void Forget(string sessionDir)
    {
        lock (ByDir)
        {
            ByDir.Remove(Path.GetFullPath(sessionDir));
        }
    }

    // ── Запуск и трекинг ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Запустить откреплённый процесс, вывод в &lt;SessionDir&gt;/detach/&lt;guid&gt;.log
    /// (stdio-пайпов НЕТ: дочерний, унаследовавший пайп, — не наша проблема, а файл живуч
    /// даже при смерти приложения). Имя лога — GUID: pid известен только ПОСЛЕ CreateProcess,
    /// а cmd открывает редирект-файл без FILE_SHARE_DELETE — переименовать открытый файл
    /// нельзя (проверено). GUID-имя тоже 1:1 на процесс; связь «pid ⇔ лог» несут ответ
    /// тула, события выхода и on-demand список (ListProcesses).
    /// </summary>
    public (Process Process, string LogPath) Launch(string command, string workingDir)
    {
        var logDir = Path.Combine(SessionDir, "detach");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"detach_{Guid.NewGuid():N}.log");
        var info = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {command} > \"{logPath}\" 2>&1",
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var p = Process.Start(info) ?? throw new InvalidOperationException("failed to start detached process");
        return (p, logPath);
    }

    // ── PTY (полка console): процесс на псевдоконсоли ──────────────────────────────────

    /// <summary>
    /// Запустить процесс на псевдоконсоли (ConPTY): у него «настоящий терминал»
    /// (ReadConsole, «нажмите клавишу», stdin, экран). Вывод — в &lt;SessionDir&gt;/detach/pty_&lt;guid&gt;.log,
    /// процесс учится как обычный detach (уведомление о выходе, processes.json, list).
    /// </summary>
    public (int Pid, string LogPath) LaunchPty(string commandLine, string workingDir)
    {
        var logDir = Path.Combine(SessionDir, "detach");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, $"pty_{Guid.NewGuid():N}.log");
        var pty = PtyProcess.Start(commandLine, workingDir, logPath);
        lock (_gate)
        {
            _ptys[pty.Pid] = new PtyInfo { Pty = pty };
        }
        // Те же гарантии, что у обычного detach: уведомление о выходе + processes.json.
        Track(pty.Pid, commandLine, logPath);
        return (pty.Pid, logPath);
    }

    /// <summary>Напечатать в терминал PTY-процесса (ввод — UTF-8, см. PtyProcess).</summary>
    public string Send(int pid, byte[] bytes)
    {
        PtyProcess? pty;
        lock (_gate)
        {
            if (!_ptys.TryGetValue(pid, out var info) || info.Pty is null)
            {
                return $"Error: pid {pid} is not a PTY process of this session " +
                       "(or the app was restarted — PTY handles are in memory, input is lost)";
            }
            pty = info.Pty;
        }
        try
        {
            pty.Send(bytes);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return $"Error: failed to write to pid {pid}: {e.Message}";
        }
        return $"sent {bytes.Length} bytes to pid {pid}";
    }

    /// <summary>
    /// Прочитать НОВЫЙ вывод PTY-процесса (с места последнего pty_read — курсор per-pid,
    /// решено с владельцем 2026-11-19: диалоговый цикл REPL самовыравнивается).
    /// Чтение — из файла лога (reader-поток PTY пишет туда; курсор переживает всё, пока
    /// менеджер жив). maxBytes — на один вызов.
    /// </summary>
    public string ReadSince(int pid, int maxBytes)
    {
        lock (_gate)
        {
            if (!_ptys.TryGetValue(pid, out var info))
            {
                return $"Error: pid {pid} is not a PTY process of this session";
            }
            var logPath = info.Pty.LogPath;
            if (!File.Exists(logPath))
            {
                return "(no output yet)";
            }
            try
            {
                var fi = new FileInfo(logPath);
                if (fi.Length < info.ReadOffset)
                {
                    info.ReadOffset = 0; // файл пересоздан (не должно быть, но честно)
                }
                var available = fi.Length - info.ReadOffset;
                if (available <= 0)
                {
                    return "(no new output)";
                }
                var toRead = (int)Math.Min(available, maxBytes);
                byte[] buffer;
                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(info.ReadOffset, SeekOrigin.Begin);
                    buffer = new byte[toRead];
                    var read = fs.Read(buffer, 0, toRead);
                    info.ReadOffset += read;
                    return Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (IOException)
            {
                return "(no new output)";
            }
        }
    }

    /// <summary>Снимок процесса для UI/диагностики (без побочных эффектов вроде сдвига PTY-курсора).</summary>
    public sealed record ProcessInfo(
        int Pid,
        string Command,
        DateTime StartedAt,
        string LogPath,
        bool Alive,
        int? ExitCode,
        DateTime? ExitedAt,
        bool IsPty);

    /// <summary>
    /// Структурированный снимок отслеживаемых процессов текущей сессии.
    /// Обновляет живость (троттлинг внутри), не двигает PTY-курсор чтения.
    /// </summary>
    public IReadOnlyList<ProcessInfo> Snapshot()
    {
        EnsureLoaded();
        RefreshLiveness();
        lock (_gate)
        {
            return _records
                .Select(r => new ProcessInfo(
                    r.Pid,
                    r.Command,
                    r.StartedAt,
                    r.LogPath,
                    r.Alive,
                    r.ExitCode,
                    r.ExitedAt,
                    _ptys.ContainsKey(r.Pid)))
                .ToList();
        }
    }

    /// <summary>
    /// On-demand список запущенных процессов (действие list в ShellTool): живые — все,
    /// мёртвые — последние 10 (чтобы видеть, что стало с недавними). State-блок
    /// намеренно показывает только PID (срез состояния не должен раздуваться длинными
    /// командами) — детали — здесь, по запросу.
    /// </summary>
    public string ListProcesses()
    {
        EnsureLoaded();
        RefreshLiveness();
        List<ProcessRecord> snapshot;
        lock (_gate)
        {
            snapshot = _records.ToList();
        }
        if (snapshot.Count == 0)
        {
            return "no tracked processes";
        }
        var alive = snapshot.Where(r => r.Alive).ToList();
        var dead = snapshot.Where(r => !r.Alive).TakeLast(10).ToList();
        var lines = alive
            .Select(r => $"pid {r.Pid}: {OneLine(r.Command)} — running {(DateTime.Now - r.StartedAt).TotalSeconds:N0}s, log: {r.LogPath}")
            .Concat(dead.Select(r =>
                $"pid {r.Pid}: {OneLine(r.Command)} — exited (code {(r.ExitCode is { } c ? c.ToString() : "unknown")}" +
                (r.ExitedAt is { } t ? $", {t:HH:mm:ss}" : "") + $"), log: {r.LogPath}"))
            .ToList();
        return string.Join("\n", lines);
    }

    // ── Персистентность (решение владельца, 2026-11-19: список переживает ребилды) ─────

    /// <summary>
    /// Ленивая загрузка персистентного списка (один раз на инстанс менеджера): чтение
    /// файла, re-track выживших (уведомления о выходе работают после рестарта приложения),
    /// проверка живости. Корrupted-файл — с чистого листа (логи на диске остаются).
    /// </summary>
    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }
            _loaded = true;
            try
            {
                if (File.Exists(RecordsPath))
                {
                    var loaded = JsonSerializer.Deserialize<List<ProcessRecord>>(File.ReadAllText(RecordsPath));
                    if (loaded is not null)
                    {
                        _records.AddRange(loaded);
                    }
                }
            }
            catch (Exception)
            {
                // нечитаемый/корrupted — начинаем с чистого листа
            }
            // Re-track выживших: после ребилда/рестарта уведомления о выходе продолжают работать.
            foreach (var r in _records.Where(r => r.Alive).ToList())
            {
                try
                {
                    var p = Process.GetProcessById(r.Pid);
                    if (p.HasExited)
                    {
                        continue;
                    }
                    _tracked.Add(new Tracked
                    {
                        Process = p,
                        Command = r.Command,
                        LogPath = r.LogPath,
                        StartedAt = r.StartedAt
                    });
                    p.EnableRaisingEvents = true;
                    p.Exited += OnProcessExited;
                }
                catch (Exception)
                {
                    // процесс уже ушёл — проверка живости пометит запись
                }
            }
            RefreshLivenessLocked();
        }
    }

    /// <summary>
    /// Проверка живости записей с alive=true (троттлинг: не чаще раза в 2 с — метод
    /// вызывается на каждом рендере state-блока): мёртвый процесс помечается явно,
    /// exit code недавно умершего доступен, давно умершего — нет (null).
    /// </summary>
    private void RefreshLiveness()
    {
        lock (_gate)
        {
            RefreshLivenessLocked();
        }
    }

    private void RefreshLivenessLocked()
    {
        var now = DateTime.Now;
        if (_lastLivenessCheck != DateTime.MinValue && (now - _lastLivenessCheck).TotalSeconds < 2)
        {
            return;
        }
        _lastLivenessCheck = now;
        var changed = false;
        foreach (var r in _records)
        {
            if (!r.Alive)
            {
                continue;
            }
            try
            {
                var p = Process.GetProcessById(r.Pid);
                if (p.HasExited)
                {
                    r.Alive = false;
                    try
                    {
                        r.ExitCode = p.ExitCode;
                    }
                    catch (InvalidOperationException)
                    {
                        r.ExitCode = null;
                    }
                    r.ExitedAt = now;
                    changed = true;
                }
            }
            catch (Exception)
            {
                // pid уже не существует (давно умер/перезанован) — мёртв, код недоступен
                r.Alive = false;
                r.ExitCode = null;
                r.ExitedAt = now;
                changed = true;
            }
        }
        if (changed)
        {
            PersistLocked();
        }
    }

    /// <summary>Записать/обновить запись о процессе (вызывать под _gate).</summary>
    private void AddRecordLocked(int pid, string command, DateTime startedAt, string logPath)
    {
        var existing = _records.FirstOrDefault(r => r.Pid == pid);
        if (existing is not null)
        {
            // pid перезанован новым процессом — оживляем запись
            existing.Alive = true;
            existing.Command = command;
            existing.StartedAt = startedAt;
            existing.LogPath = logPath;
            existing.ExitCode = null;
            existing.ExitedAt = null;
        }
        else
        {
            _records.Add(new ProcessRecord
            {
                Pid = pid,
                Command = command,
                StartedAt = startedAt,
                LogPath = logPath,
                Alive = true
            });
        }
        PersistLocked();
    }

    /// <summary>Атомарная публикация файла (tmp + move, паттерн WakeSignalStore). Под _gate.</summary>
    private void PersistLocked()
    {
        try
        {
            while (_records.Count > MaxRecords)
            {
                _records.RemoveAt(0);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(RecordsPath)!);
            var tmp = RecordsPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_records, JsonOpts));
            File.Move(tmp, RecordsPath, overwrite: true);
        }
        catch (Exception)
        {
            // персист best-effort: в-памяти состояние первично
        }
    }

    /// <summary>
    /// Поставить процесс на учёт для уведомления о выходе (Exited → событие → wake/state).
    /// Гонку «умер между проверкой и подпиской» закрывает ручной RecordExit после подписки
    /// (идемпотентен — двойной вызов безвреден).
    /// </summary>
    public void Track(int pid, string command, string logPath)
    {
        Process? p;
        try
        {
            p = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return; // уже мёртв — учить нечего
        }
        catch (InvalidOperationException)
        {
            return; // процесс завершился между GetProcessById и обращением
        }
        catch (Win32Exception)
        {
            return; // нет доступа к процессу (OpenProcess) / эфемерный сбой ОС — не валим ход
        }
        lock (_gate)
        {
            bool hasExited;
            try { hasExited = p.HasExited; }
            catch (Win32Exception) { hasExited = true; }   // нет доступа → считаем мёртвым
            catch (InvalidOperationException) { hasExited = true; }
            if (hasExited)
            {
                p.Dispose();
                return;
            }
            _tracked.Add(new Tracked
            {
                Process = p,
                Command = command,
                LogPath = logPath,
                StartedAt = DateTime.Now
            });
            p.EnableRaisingEvents = true;
            p.Exited += OnProcessExited;
            AddRecordLocked(pid, command, DateTime.Now, logPath);
        }
        if (p.HasExited)
        {
            RecordExit(pid);
        }
    }

    private void OnProcessExited(object? sender, EventArgs _)
    {
        int pid;
        try
        {
            pid = ((Process)sender!).Id;
        }
        catch (InvalidOperationException)
        {
            return;
        }
        RecordExit(pid);
    }

    private void RecordExit(int pid)
    {
        ExitEvent? ev = null;
        lock (_gate)
        {
            var idx = _tracked.FindIndex(t => t.Process.Id == pid);
            if (idx >= 0)
            {
                var t = _tracked[idx];
                _tracked.RemoveAt(idx);
                int exitCode;
                try
                {
                    exitCode = t.Process.ExitCode;
                }
                catch (InvalidOperationException)
                {
                    exitCode = -1;
                }
                ev = new ExitEvent(pid, t.Command, exitCode, t.StartedAt, DateTime.Now, t.LogPath);
                _pendingExits.Add(ev);
                while (_pendingExits.Count > MaxPendingExits)
                {
                    _pendingExits.RemoveAt(0);
                }
                // Персистентная запись: смерть помечается явно (переживает рестарт).
                var rec = _records.FirstOrDefault(r => r.Pid == pid);
                if (rec is not null)
                {
                    rec.Alive = false;
                    rec.ExitCode = exitCode;
                    rec.ExitedAt = DateTime.Now;
                }
                PersistLocked();
                // PTY: процесс умер — хэндлы больше не нужны (reader-поток сам закончится).
                if (_ptys.Remove(pid, out var ptyInfo))
                {
                    ptyInfo.Pty.Dispose();
                }
            }
        }
        if (ev is not null)
        {
            TryWakeIfIdle();
        }
    }

    // ── Доставка (паттерн pigeon) ───────────────────────────────────────────────────────

    /// <summary>
    /// Недоставленные события выхода + свободный чат → wake со ВСЕМИ событиями батчем.
    /// Вызывается из Exited-обработчика (сразу) и из pump 20-с тика (ChatViewModel):
    /// занятый чат видит события в state-блоке, доставляются они, когда чат освободится.
    /// </summary>
    public void TryWakeIfIdle()
    {
        List<ExitEvent> batch;
        Action<string>? wake;
        lock (_gate)
        {
            if (_pendingExits.Count == 0 || _isBusy is null || _wake is null)
            {
                return;
            }
            if (_isBusy())
            {
                return;
            }
            batch = _pendingExits.ToList();
            _pendingExits.Clear();
            wake = _wake;
        }
        wake(BuildWakeMessage(batch));
    }

    internal static string BuildWakeMessage(IReadOnlyList<ExitEvent> batch)
    {
        var lines = batch
            .Select(e => $"- «{OneLine(e.Command)}» (pid {e.Pid}): exit code {e.ExitCode}, " +
                         $"ran {(e.ExitedAt - e.StartedAt).TotalSeconds:N0}s. Log: {e.LogPath}")
            .ToList();
        return "[detach] Detached process(es) finished:\n" + string.Join("\n", lines) +
               "\nCheck the log if you need details (read_file). If you already handled this, just acknowledge and stop.";
    }

    /// <summary>
    /// Заметки state-блока (метка "detach"): (1) живые процессы — только PID (срез
    /// состояния рендерится в каждое сообщение и не чистится ретроспективно — длинная
    /// строка с командами жила бы в каждом рендере; детали — on-demand, ListProcesses);
    /// (2) недоставленные события выхода.
    /// </summary>
    public IReadOnlyList<StateAnnounce> GetAnnounces()
    {
        EnsureLoaded();
        RefreshLiveness();
        var messages = new List<string>();
        lock (_gate)
        {
            var pids = _records.Where(r => r.Alive).Select(r => r.Pid.ToString()).ToList();
            if (pids.Count > 0)
            {
                messages.Add("running: " + string.Join(", ", pids));
            }
            messages.AddRange(_pendingExits
                .Select(e => $"process «{OneLine(e.Command)}» (pid {e.Pid}) exited with code {e.ExitCode} " +
                             $"after {(e.ExitedAt - e.StartedAt).TotalSeconds:N0}s. Log: {e.LogPath}"));
        }
        if (messages.Count == 0)
        {
            return [];
        }
        return [new StateAnnounce { Label = "detach", Messages = messages }];
    }

    // ── Потомки (паттерн «start») ───────────────────────────────────────────────────────

    /// <summary>
    /// Живые дети процесса (WMI через PowerShell, ~1 с): для ветки «cmd умер мгновенно»
    /// (паттерн start) — найти реальный процесс, чтобы отслеживать его. Best-effort:
    /// при любой проблеме — пустой список.
    /// </summary>
    public static async Task<List<(int Pid, string Name)>> FindLiveChildrenAsync(int parentPid, CancellationToken ct)
    {
        var result = new List<(int, string)>();
        try
        {
            var psi = new ProcessStartInfo(
                "powershell.exe",
                $"-NoProfile -NonInteractive -Command \"(Get-CimInstance Win32_Process -Filter 'ParentProcessId={parentPid}') | ConvertTo-Json -Compress\"")
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var ps = Process.Start(psi);
            if (ps is null)
            {
                return result;
            }
            var json = await ps.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(15), ct);
            if (!ps.WaitForExit(2000))
            {
                try
                {
                    ps.Kill();
                }
                catch (InvalidOperationException)
                {
                }
                return result;
            }
            if (string.IsNullOrWhiteSpace(json))
            {
                return result;
            }
            using var doc = JsonDocument.Parse(json);
            var elements = doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().ToList()
                : [doc.RootElement];
            foreach (var el in elements)
            {
                var pid = el.GetProperty("ProcessId").GetInt32();
                var name = el.TryGetProperty("Name", out var n) ? n.GetString() ?? "?" : "?";
                result.Add((pid, name));
            }
        }
        catch
        {
            // best-effort: WMI недоступно / таймаут / парс — детей нет, ошибки нет
        }
        return result;
    }

    private static string OneLine(string text)
    {
        var one = text.Replace('\r', ' ').Replace('\n', ' ');
        return one.Length <= 100 ? one : one[..100] + "…";
    }
}
