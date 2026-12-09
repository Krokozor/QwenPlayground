using System.Diagnostics;
using System.Text;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Detach;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// Полка console (ConPTY): интеракция с консольными процессами. Процесс на псевдоконсоли
/// — «настоящий терминал»: ReadConsole («нажмите любую клавишу»), stdin, экран.
/// Трекинг — общий с shell detach (DetachManager): лог в сессии, processes.json,
/// уведомление о выходе. Хэндлы PTY — в памяти: после ребилда приложения процесс можно
/// читать (лог) и ждать (exit), но печатать в него нельзя.
/// </summary>

[Tool("pty_start", "Start a process on a pseudo-console (Windows ConPTY): it has a REAL terminal — " +
    "console input (ReadConsole, 'Press any key to continue' prompts), stdin reading and screen " +
    "output all work. Output goes to the session's detach/pty_<guid>.log; the process is tracked " +
    "like a shell detach (you are notified when it exits). Use pty_send to type into it and " +
    "pty_read to read new output. For simple commands WITHOUT interaction use the shell tool " +
    "instead; for GUI apps (mouse clicks on windows) use the desktop shelf.",
    ToolGroup.Console, Order = 600)]
public sealed class PtyStartTool : AgentTool
{
    [ToolParameter("Command to run (cmd syntax by default; PowerShell via interpreter=powershell)", Required = true)]
    public string Command { get; set; } = string.Empty;

    [ToolParameter("Interpreter: 'cmd' (default) or 'powershell'")]
    public string Interpreter { get; set; } = "cmd";

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Command))
        {
            return "Error: 'command' is required";
        }
        if (context.SessionDir is not { } sessionDir)
        {
            return "Error: pty_start requires a session context (no session dir)";
        }

        var powershell = string.Equals(Interpreter, "powershell", StringComparison.OrdinalIgnoreCase);
        var commandLine = powershell
            ? "powershell -NoProfile -NonInteractive -EncodedCommand " +
              Convert.ToBase64String(Encoding.Unicode.GetBytes(PowerShellPreamble + Command))
            : $"cmd /c chcp 65001 >nul & {Command}";

        var manager = DetachManager.For(sessionDir);
        var (pid, logPath) = manager.LaunchPty(commandLine, context.ProjectRoot);

        // Мгновенный краш (опечатка в команде) — ловим коротким поллингом, как shell detach.
        try
        {
            var deadline = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    if (Process.GetProcessById(pid).HasExited)
                    {
                        break;
                    }
                }
                catch (ArgumentException)
                {
                    break;
                }
                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        bool exited;
        try
        {
            exited = Process.GetProcessById(pid).HasExited;
        }
        catch (ArgumentException)
        {
            exited = true;
        }
        if (exited)
        {
            var tail = File.Exists(logPath)
                ? "\n--- log tail ---\n" + string.Join("\n", File.ReadAllLines(logPath).TakeLast(10))
                : "";
            return $"pty: process exited immediately. Log: {logPath}{tail}";
        }

        return $"pty: running (pid {pid}). Log: {logPath}. " +
               $"Type into it with pty_send (text/keys), read new output with pty_read. " +
               $"Kill: taskkill /pid {pid} /T /F. You will be notified when it exits.";
    }

    /// <summary>
    /// Преамбула PowerShell на PTY: кодировки консоли → UTF-8 (SetConsoleCP/OutputCP через
    /// Console.Input/OutputEncoding), гашение progress-шума. Без этого ввод/вывод
    /// декодируются в OEM-кодировке (437) и кириллица гниёт.
    /// </summary>
    internal const string PowerShellPreamble =
        "[Console]::InputEncoding=[Text.Encoding]::UTF8; " +
        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
        "$ProgressPreference='SilentlyContinue'; ";
}

[Tool("pty_send", "Type into a PTY process's terminal (started by pty_start): text and/or a special key. " +
    "Keys: enter, tab, escape, backspace, ctrl_c, ctrl_d, up, down, left, right, home, end, delete, " +
    "insert, f1-f12. Newlines in text become Enter. After sending, read the response with pty_read. " +
    "For 'Press any key to continue' prompts send any key (e.g. key=enter or text=x).",
    ToolGroup.Console, Order = 601)]
public sealed class PtySendTool : AgentTool
{
    [ToolParameter("PID of the PTY process (from pty_start)", Required = true)]
    public int Pid { get; set; }

    [ToolParameter("Text to type (UTF-8; newlines become Enter)")]
    public string Text { get; set; } = string.Empty;

    [ToolParameter("Special key to press after the text: enter, tab, escape, backspace, ctrl_c, ctrl_d, " +
        "up, down, left, right, home, end, delete, insert, f1-f12")]
    public string Key { get; set; } = string.Empty;

    [ToolParameter("Press Enter after the text (default true; set false to type without submitting)")]
    public bool Enter { get; set; } = true;

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (context.SessionDir is not { } sessionDir)
        {
            return Task.FromResult("Error: pty_send requires a session context (no session dir)");
        }
        var manager = DetachManager.For(sessionDir);
        var bytes = BuildInputBytes(Text, Key, Enter, out var error);
        if (error is not null)
        {
            return Task.FromResult($"Error: {error}");
        }
        return Task.FromResult(manager.Send(Pid, bytes));
    }

    /// <summary>Собрать байты ввода: текст (UTF-8, \n→\r) + спец-клавиша + Enter.</summary>
    internal static byte[] BuildInputBytes(string text, string key, bool enter, out string? error)
    {
        error = null;
        var buffer = new List<byte>();
        if (text.Length > 0)
        {
            buffer.AddRange(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r")));
        }
        if (key.Length > 0)
        {
            if (!TryGetKeyBytes(key, out var keyBytes))
            {
                error = $"unknown key '{key}' (supported: enter, tab, escape, backspace, ctrl_c, ctrl_d, " +
                        "up, down, left, right, home, end, delete, insert, f1-f12)";
                return [];
            }
            buffer.AddRange(keyBytes);
        }
        if (enter)
        {
            buffer.Add(0x0D);
        }
        if (buffer.Count == 0)
        {
            error = "nothing to send (text empty and no key)";
            return [];
        }
        return [.. buffer];
    }

    /// <summary>Спец-клавиша → байты терминала (ANSI/VT-последовательности + контрольные).</summary>
    internal static bool TryGetKeyBytes(string key, out byte[] bytes)
    {
        static byte[] Seq(params int[] codes)
        {
            var result = new byte[codes.Length];
            for (var i = 0; i < codes.Length; i++)
            {
                result[i] = (byte)codes[i];
            }
            return result;
        }
        const byte Esc = 0x1B;
        bytes = key.ToLowerInvariant() switch
        {
            "enter" => [0x0D],
            "tab" => [0x09],
            "escape" => [Esc],
            "backspace" => [0x08],
            "ctrl_c" => [0x03],
            "ctrl_d" => [0x04],
            "up" => Seq(Esc, '[', 'A'),
            "down" => Seq(Esc, '[', 'B'),
            "right" => Seq(Esc, '[', 'C'),
            "left" => Seq(Esc, '[', 'D'),
            "home" => Seq(Esc, '[', 'H'),
            "end" => Seq(Esc, '[', 'F'),
            "delete" => Seq(Esc, '[', '3', '~'),
            "insert" => Seq(Esc, '[', '2', '~'),
            "f1" => Seq(Esc, 'O', 'P'),
            "f2" => Seq(Esc, 'O', 'Q'),
            "f3" => Seq(Esc, 'O', 'R'),
            "f4" => Seq(Esc, 'O', 'S'),
            "f5" => Seq(Esc, '[', '1', '5', '~'),
            "f6" => Seq(Esc, '[', '1', '7', '~'),
            "f7" => Seq(Esc, '[', '1', '8', '~'),
            "f8" => Seq(Esc, '[', '1', '9', '~'),
            "f9" => Seq(Esc, '[', '2', '0', '~'),
            "f10" => Seq(Esc, '[', '2', '1', '~'),
            "f11" => Seq(Esc, '[', '2', '3', '~'),
            "f12" => Seq(Esc, '[', '2', '4', '~'),
            _ => []
        };
        return bytes.Length > 0;
    }
}

[Tool("pty_read", "Read NEW output from a PTY process (started by pty_start): returns everything that " +
    "appeared since the last pty_read for this PID (per-process cursor), so a REPL dialog loop is " +
    "self-delimiting: send → read → send → read. Returns '(no new output)' when nothing new. " +
    "The full history is in the log file (read_file).",
    ToolGroup.Console, Order = 602)]
public sealed class PtyReadTool : AgentTool
{
    [ToolParameter("PID of the PTY process (from pty_start)", Required = true)]
    public int Pid { get; set; }

    [ToolParameter("Maximum bytes to return in one call (default 65536)")]
    public int MaxBytes { get; set; } = 65536;

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        if (context.SessionDir is not { } sessionDir)
        {
            return Task.FromResult("Error: pty_read requires a session context (no session dir)");
        }
        var manager = DetachManager.For(sessionDir);
        return Task.FromResult(manager.ReadSince(Pid, Math.Max(MaxBytes, 256)));
    }
}
