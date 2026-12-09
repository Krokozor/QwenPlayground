using System.Diagnostics;
using System.IO;
using System.Net.Http;

namespace QwenPlayground.Launcher;

/// <summary>
/// QwenRig как standalone-сервис (Phase 5): когда харнесс НЕ запущен, rig живёт
/// сам — QwenRig.exe --rest, запущенный лаунчером. Когда харнесс запущен — его
/// MCP-вотчдог поднимает собственный rig (dotnet QwenRig.dll --mcp), и standalone
/// должен уступить: два процесса не могут делить sessions/ и порт 8199.
///
/// Правила:
/// - «Запустить»: если 8199 уже отвечает — ничего не делаем (кто-то уже обслуживает).
/// - «Запустить» при живом харнессе — отказ: rig поднимет MCP-вотчдог.
/// - «Запустить приложение» (харнесс) — standalone rig останавливается: порт и
///   данные передаются MCP-инстансу.
/// - Автозапуск (RigAutoStart): при открытии лаунчера, если харнесс не запущен
///   и rig не отвечает — standalone поднимается.
///
/// Отдельный watchdog-цикл не нужен: standalone — обычный дочерний процесс,
/// а rig сам по себе устойчив (health-монитор провайдеров, атомарные записи).
/// Если процесс умрёт — кнопка «Запустить» поднимет его снова.
/// </summary>
public static class RigService
{
    public const int Port = 8199;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>Сборка rig (apphost). Debug-сборка — та, что использует MCP-конфиг харнесса.</summary>
    public static string ExePath(string workspaceRoot) =>
        Path.Combine(workspaceRoot, "FunStuff", "QwenRig", "src", "QwenRig.App", "bin", "Debug", "net10.0", "QwenRig.exe");

    public static string HealthUrl => $"http://127.0.0.1:{Port}/health";

    /// <summary>Кто-то отвечает на 8199 (standalone или MCP-инстанс харнесса).</summary>
    public static async Task<bool> IsRunningAsync()
    {
        try
        {
            var response = await Http.GetAsync(HealthUrl);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Standalone-инстанс (apphost QwenRig.exe) жив.</summary>
    public static bool IsStandaloneRunning()
    {
        try
        {
            return Process.GetProcessesByName("QwenRig").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Харнесс (QwenPlayground.App) запущен — его MCP-вотчдог owns rig.</summary>
    public static bool IsAppRunning()
    {
        try
        {
            return Process.GetProcessesByName("QwenPlayground.App").Length > 0;
        }
        catch
        {
            return false;
        }
    }

    public static string StatusText(string workspaceRoot)
    {
        if (IsStandaloneRunning())
            return "standalone запущен (QwenRig.exe --rest)";
        if (IsAppRunning())
            return "под управлением MCP-вотчдога харнесса";
        return File.Exists(ExePath(workspaceRoot)) ? "остановлен" : "не собран (dotnet build QwenRig.slnx)";
    }

    /// <summary>
    /// Запустить standalone rig и дождаться /health (до 20 с).
    /// Возвращает (ok, сообщение для статуса).
    /// </summary>
    public static async Task<(bool ok, string msg)> StartAsync(string workspaceRoot)
    {
        if (await IsRunningAsync())
            return (true, "rig уже отвечает на :8199 — ничего не запускаю");

        if (IsAppRunning())
            return (false, "харнесс запущен — rig поднимет его MCP-вотчдог, standalone не нужен");

        var exe = ExePath(workspaceRoot);
        if (!File.Exists(exe))
            return (false, "сборка не найдена: " + exe);

        try
        {
            Process.Start(new ProcessStartInfo(exe, "--rest")
            {
                WorkingDirectory = Path.GetDirectoryName(exe) ?? workspaceRoot,
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex)
        {
            return (false, "не удалось запустить: " + ex.Message);
        }

        // Дождались ли: до 20 с, опрос каждые 500 мс.
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (await IsRunningAsync())
                return (true, "standalone запущен, :8199 отвечает");
        }
        return (false, "процесс запущен, но :8199 не ответил за 20 с");
    }

    /// <summary>
    /// Остановить standalone rig (QwenRig.exe). MCP-инстанс харнесса (dotnet) не трогаем.
    /// </summary>
    public static (bool ok, string msg) StopAsync()
    {
        var stopped = 0;
        try
        {
            foreach (var process in Process.GetProcessesByName("QwenRig"))
            {
                process.Kill();
                process.Dispose();
                stopped++;
            }
        }
        catch (Exception ex)
        {
            return (false, "не удалось остановить: " + ex.Message);
        }
        return stopped > 0
            ? (true, $"standalone остановлен (процессов: {stopped})")
            : (true, "standalone не был запущен");
    }
}
