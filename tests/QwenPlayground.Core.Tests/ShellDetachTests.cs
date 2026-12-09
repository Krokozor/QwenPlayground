using System.Diagnostics;
using QwenPlayground.Core.Detach;
using QwenPlayground.Core.Tools;
using QwenPlayground.Core.Tools.Builtins;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Shell detach (решение владельца, 2026-11-19): per-процесс логи в папке сессии,
/// события выхода в state-блоке (метка "detach"), wake СОБСТВЕННОГО чата, когда он
/// свободен (паттерн pigeon: busy — заметка в state, idle — отдельный ход).
/// </summary>
public sealed class ShellDetachTests : IDisposable
{
    private readonly string _project;
    private readonly string _session;

    public ShellDetachTests()
    {
        _project = Path.Combine(Path.GetTempPath(), "qpw_detach_" + Guid.NewGuid().ToString("N"));
        _session = Path.Combine(_project, "session");
    }

    private void Init() => Directory.CreateDirectory(_session);

    public void Dispose()
    {
        DetachManager.Forget(_session);
        try
        {
            Directory.Delete(_project, recursive: true);
        }
        catch (IOException)
        {
            // файлы ещё держат живые процессы — не критично
        }
    }

    private ToolContext Context() => new(_project, sessionDir: _session);

    [Fact]
    public async Task Detach_RunningProcess_ExitIsAnnouncedAndWakesOwnChat()
    {
        Init();
        var busy = true;
        string? woken = null;
        DetachManager.Register(_session, () => busy, w => woken = w);

        var tool = new ShellTool
        {
            Command = "powershell -NoProfile -Command Start-Sleep -Seconds 60",
            Detach = true
        };
        var result = await tool.ExecuteAsync(Context(), CancellationToken.None);
        Assert.Contains("running (pid", result);

        var pid = ExtractPid(result);
        var manager = DetachManager.For(_session);

        Process.GetProcessById(pid).Kill(entireProcessTree: true);

        // Событие появляется в анонсере; чат «занят» — wake ещё нет.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline && manager.GetAnnounces().Count == 0)
        {
            await Task.Delay(100);
        }
        var announces = manager.GetAnnounces();
        Assert.Single(announces);
        Assert.Equal("detach", announces[0].Label);
        Assert.Contains($"pid {pid}", announces[0].Messages[0]);
        Assert.Null(woken);

        // Чат освободился → wake со всеми событиями, доска очищена.
        busy = false;
        manager.TryWakeIfIdle();
        Assert.NotNull(woken);
        Assert.Contains($"pid {pid}", woken!);
        Assert.Empty(manager.GetAnnounces());
    }

    [Fact]
    public async Task Detach_Log_GoesToSessionDetachDir()
    {
        Init();
        DetachManager.Register(_session, () => true, _ => { });

        var tool = new ShellTool { Command = "exit 7", Detach = true };
        var result = await tool.ExecuteAsync(Context(), CancellationToken.None);
        Assert.Contains("exited immediately (code 7)", result);

        // Лог — в папке СЕССИИ, per-процесс файл, путь — в ответе тула.
        var logs = Directory.GetFiles(Path.Combine(_session, "detach"), "*.log");
        Assert.Single(logs);
        Assert.Contains(logs[0], result);
    }

    [Fact]
    public async Task Shell_Timeout_ReturnsPartialOutput()
    {
        Directory.CreateDirectory(_project);
        var tool = new ShellTool
        {
            Command = "powershell -NoProfile -Command \"1..100 | ForEach-Object { Write-Host $_; Start-Sleep -Milliseconds 300 }\"",
            TimeoutSeconds = 3
        };
        var result = await tool.ExecuteAsync(new ToolContext(_project), CancellationToken.None);
        Assert.Contains("timeout after 3s", result);
        Assert.Contains("partial output", result);
        // PowerShell успел напечатать хотя бы первую строку до таймаута.
        Assert.Matches(@"\b1\b", result);
    }

    [Fact]
    public async Task Detach_ProcessList_SurvivesManagerRestart()
    {
        Init();
        DetachManager.Register(_session, () => true, _ => { });

        var tool = new ShellTool
        {
            Command = "powershell -NoProfile -Command Start-Sleep -Seconds 60",
            Detach = true
        };
        var result = await tool.ExecuteAsync(Context(), CancellationToken.None);
        var pid = ExtractPid(result);
        Assert.Contains("running (pid", result);

        // «Рестарт приложения»: старый менеджер забыт, новый поднимает список из файла.
        DetachManager.Forget(_session);
        var reloaded = DetachManager.For(_session);
        var list = reloaded.ListProcesses();
        Assert.Contains($"pid {pid}", list);
        Assert.Contains("running", list);

        // State-строка по-прежнему показывает PID (процесс жив).
        Assert.Contains(reloaded.GetAnnounces().SelectMany(a => a.Messages), m => m.Contains($"running: {pid}"));

        // Убиваем процесс → запись помечается мёртвой явно, list это показывает.
        Process.GetProcessById(pid).Kill(entireProcessTree: true);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            list = reloaded.ListProcesses();
            if (list.Contains("exited"))
            {
                break;
            }
            await Task.Delay(200);
        }
        Assert.Contains("exited", list);
        Assert.DoesNotContain(reloaded.GetAnnounces().SelectMany(a => a.Messages), m => m.Contains($"running: {pid}"));
    }

    [Fact]
    public async Task Shell_PowerShellInterpreter_RunsAndReturnsOutput()
    {
        Directory.CreateDirectory(_project);
        var tool = new ShellTool
        {
            Command = "Write-Output 'hello-ps'; Write-Output 'line2'",
            Interpreter = "powershell",
            TimeoutSeconds = 30
        };
        var result = await tool.ExecuteAsync(new ToolContext(_project), CancellationToken.None);
        Assert.Contains("exit code: 0", result);
        Assert.Contains("hello-ps", result);
        Assert.Contains("line2", result);
    }

    [Fact]
    public async Task Shell_PowerShellInterpreter_QuotingIsSafe()
    {
        // Весь смысл -EncodedCommand: кавычки, & и | в команде не ломаются.
        Directory.CreateDirectory(_project);
        var tool = new ShellTool
        {
            Command = "Write-Output \"a & b | c\"; Write-Output 'x\"y'",
            Interpreter = "powershell",
            TimeoutSeconds = 30
        };
        var result = await tool.ExecuteAsync(new ToolContext(_project), CancellationToken.None);
        Assert.Contains("a & b | c", result);
        Assert.Contains("x\"y", result);
    }

    [Fact]
    public async Task Shell_ListAction_ReturnsTrackedOrEmpty()
    {
        Init();
        DetachManager.Register(_session, () => true, _ => { });

        // Мгновенно вышедший процесс в список не попадает (ответ тула уже сообщил о нём).
        var tool = new ShellTool { Command = "exit 5", Detach = true };
        await tool.ExecuteAsync(Context(), CancellationToken.None);

        var listTool = new ShellTool { Action = "list" };
        var result = await listTool.ExecuteAsync(Context(), CancellationToken.None);
        Assert.Contains("no tracked processes", result);
    }

    private static int ExtractPid(string result)
    {
        var idx = result.IndexOf("(pid ", StringComparison.Ordinal);
        Assert.True(idx >= 0, $"pid не найден в ответе: {result}");
        var start = idx + 5;
        var end = start;
        while (end < result.Length && char.IsDigit(result[end]))
        {
            end++;
        }
        return int.Parse(result[start..end]);
    }
}
