using System.Diagnostics;
using System.Text;
using QwenPlayground.Core.Detach;

namespace QwenPlayground.Core.Tools.Builtins;

[Tool("shell", "Run a shell command in the project root (cmd.exe /c by default, or PowerShell via " +
    "interpreter=powershell). Returns exit code and output. " +
    "With detach=true the command runs as a long-lived process: output goes to the session's " +
    "detach/<guid>.log, the tool returns immediately with the PID, and the process keeps running " +
    "after the turn (use for games/servers/GUI apps; you are responsible for terminating it later, " +
    "e.g. taskkill). You are notified when a detached process exits. " +
    "With action=list it lists the processes you launched in detached mode (pid, command, log).", Order = 500)]
public sealed class ShellTool : AgentTool
{
    [ToolParameter("Command to execute", Required = false)]
    public string Command { get; set; } = string.Empty;

    [ToolParameter("Timeout in seconds")]
    public int TimeoutSeconds { get; set; } = 60;

    [ToolParameter("Run detached: no stdio pipes (a child inheriting a pipe would hang the wait), " +
        "output to the session's detach/<guid>.log, returns immediately with the PID. The process " +
        "survives the turn; you are notified when it exits.")]
    public bool Detach { get; set; }

    [ToolParameter("Interpreter: 'cmd' (default) or 'powershell'. The powershell command is passed " +
        "via -EncodedCommand, so quoting and non-ASCII characters are safe.")]
    public string Interpreter { get; set; } = "cmd";

    [ToolParameter("Action: 'run' (default, execute Command) or 'list' (list detached processes you launched)")]
    public string Action { get; set; } = "run";

    // Подсказка для подтверждения пользователя (TryConfirm), НЕ граница безопасности:
    // агент имеет полный доступ к shell, список не блокирует ничего критичного
    // (и YoloMode авто-одобряет).
    //
    // Regex с границами СЛОВ (а не подстрока): «del » ловил «model»/«delete», «format » —
    // «formatted». Честно: коммит e3a2cf2 (2026-09-04) ЗАЯВИЛ word-boundary fix, которого
    // в diff не было (аудит 2026-10-13) — сам фикс сделан только сейчас.
    //
    // Состав — под cmd.exe (shell этого тула): del/erase (удаление файлов), rd/rmdir
    // (удаление каталогов), format (форматирование), shutdown, taskkill, diskpart,
    // remove-item (PowerShell). «rm» исключён сознательно: в cmd.exe его нет, а
    // «git rm» — частая безобидная команда (ложное срабатывание).
    private static readonly System.Text.RegularExpressions.Regex DangerousCommand = new(
        @"\b(del|erase|rd|rmdir|format|shutdown|taskkill|diskpart|remove-item)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        // on-demand список запущенных в detach процессов (state-блок показывает только PID).
        if (string.Equals(Action, "list", StringComparison.OrdinalIgnoreCase))
        {
            var manager = context.SessionDir is { } sdList ? DetachManager.For(sdList) : null;
            return manager is null
                ? "no session context — cannot list detached processes"
                : manager.ListProcesses();
        }

        if (string.IsNullOrWhiteSpace(Command))
        {
            return "Error: 'command' is required for action=run";
        }

        var powershell = string.Equals(Interpreter, "powershell", StringComparison.OrdinalIgnoreCase);

        if (DangerousCommand.IsMatch(Command))
        {
            var pendingConfirm = context.Scope.TryConfirm(
                $"Агент хочет выполнить потенциально опасную команду:\n{Command}", cancellationToken);
            if (pendingConfirm is null)
            {
                return "Error: dangerous command requires user confirmation, which is unavailable in this context";
            }
            if (!await pendingConfirm)
            {
                return "Error: user rejected the command";
            }
        }

        if (Detach)
        {
            // Деташенный запуск: stdio-редиректов НЕТ — пайп не создаётся, и дочерний процесс
            // (напр. игра, запущенная через start) не может удержать его. Вывод команды
            // редиректится в лог внутри самой cmd-строки.
            var manager = context.SessionDir is { } sd ? DetachManager.For(sd) : null;
            var (detached, logPath) = manager is not null
                ? manager.Launch(BuildCommandString(Command, powershell), context.ProjectRoot)
                : StartLegacyDetach(BuildCommandString(Command, powershell), context.ProjectRoot);

            // Короткий поллинг (100 мс, до 2 с), чтобы поймать мгновенный краш
            // (опечатка в пути и т.п.) — раньше фиксированная пауза 2 с.
            var deadline = Environment.TickCount64 + 2000;
            try
            {
                while (!detached.HasExited && Environment.TickCount64 < deadline)
                {
                    await Task.Delay(100, cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                // Ход отменён, но процесс по смыслу detach живёт дальше: хотя бы учтём его,
                // чтобы о выходе сообщили.
                manager?.Track(detached.Id, Command, logPath);
                throw;
            }

            if (detached.HasExited)
            {
                var exitCode = SafeExitCode(detached);
                // Паттерн «start»: cmd умер, но породил живого потомка — учим его
                // (best-effort, WMI ~1 с; ветка редкая).
                if (manager is not null)
                {
                    var children = await DetachManager.FindLiveChildrenAsync(detached.Id, cancellationToken);
                    foreach (var (childPid, _) in children)
                    {
                        manager.Track(childPid, Command, logPath);
                    }
                    if (children.Count > 0)
                    {
                        var names = string.Join(", ", children.Select(c => $"{c.Name} (pid {c.Pid})"));
                        return $"detached: cmd exited (code {exitCode}), but launched {names} — " +
                               $"tracking, you will be notified when it exits. Log: {logPath}";
                    }
                }
                var tail = File.Exists(logPath)
                    ? "\n--- log tail ---\n" + string.Join("\n", File.ReadAllLines(logPath).TakeLast(10))
                    : "";
                return $"detached: process exited immediately (code {exitCode}). Log: {logPath}{tail}";
            }

            manager?.Track(detached.Id, Command, logPath);
            return $"detached: running (pid {detached.Id}). Log: {logPath}. " +
                   $"You are responsible for terminating it later: taskkill /pid {detached.Id} /T /F (or by image name). " +
                   $"You will be notified when it exits.";
        }

        // Синхронный режим: cmd — как всегда; powershell — напрямую (без cmd-обёртки),
        // команда через -EncodedCommand: кавычки и не-ASCII безопасны по построению.
        var startInfo = powershell
            ? new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -EncodedCommand " +
                            Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellCommand(Command))),
                WorkingDirectory = context.ProjectRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
            : new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + Command,
                WorkingDirectory = context.ProjectRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

        using var process = new Process { StartInfo = startInfo };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken).WaitAsync(TimeSpan.FromSeconds(Math.Max(TimeoutSeconds, 1)), cancellationToken);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            // Собранный до таймаута вывод не выбрасываем: «сколько успело» — ценная
            // диагностика (лог сервера, прогресс загрузки).
            var partial = stdout.ToString() + stderr.ToString();
            return string.IsNullOrWhiteSpace(partial)
                ? $"Error: timeout after {TimeoutSeconds}s"
                : $"Error: timeout after {TimeoutSeconds}s (process killed)\n--- partial output ---\n{partial}";
        }
        catch (OperationCanceledException)
        {
            // Ход отменён пользователем: без Kill процесс-сирота (например, недобитый dotnet build)
            // продолжал бы работать после остановки агента.
            process.Kill(entireProcessTree: true);
            throw;
        }

        var text = stdout.ToString() + stderr.ToString();
        // Полный вывод уходит в AgentLoop, где автокаппинг (CapToolOutput) при >8 КБ сохраняет
        // его в attachments/ сообщения и оставляет превью. Здесь не каппим: иначе полный
        // вывод теряется до того, как автокаппинг успеет его сохранить.
        return $"exit code: {process.ExitCode}\n{text}";
    }

    /// <summary>
    /// Команда для cmd-обёртки: PowerShell — через -EncodedCommand (base64 UTF-16LE):
    /// командная строка остаётся чистым ASCII, кавычки и не-ASCII в команде безопасны.
    /// </summary>
    internal static string BuildCommandString(string command, bool powershell)
    {
        if (!powershell)
        {
            return command;
        }
        var b64 = Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellCommand(command)));
        return $"powershell -NoProfile -NonInteractive -EncodedCommand {b64}";
    }

    /// <summary>
    /// Обёртка PowerShell-команды: гашение progress-потока — при редиректе stdout
    /// прогресс («Preparing modules...») вываливается в CLIXML-шум на вывод.
    /// </summary>
    internal static string PowerShellCommand(string command) =>
        "$ProgressPreference='SilentlyContinue'; " + command;

    /// <summary>
    /// Контекст без сессии (тесты/оркестратор): прежнее поведение — общий лог в
    /// logs/ проекта, без менеджера и уведомлений.
    /// </summary>
    private static (Process Process, string LogPath) StartLegacyDetach(string command, string projectRoot)
    {
        var logDir = Path.Combine(projectRoot, "logs");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "shell_detach.log");
        var info = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c {command} > \"{logPath}\" 2>&1",
            WorkingDirectory = projectRoot,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var p = Process.Start(info) ?? throw new InvalidOperationException("failed to start detached process");
        return (p, logPath);
    }

    private static int SafeExitCode(Process p)
    {
        try
        {
            return p.ExitCode;
        }
        catch (InvalidOperationException)
        {
            return -1;
        }
    }
}
