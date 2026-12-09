using System.Diagnostics;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Qcp;
using QwenPlayground.Core.SelfBuild;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Phase 4.2: QcpServerManager (lifecycle, namespaced-роутинг тулов) + QcpStateAnnouncer
/// (ambient state). End-to-end на реальном stdio-процессе (qcp_test_server.py).
/// </summary>
[Collection("process-integration")]
public class QcpServerManagerTests
{
    private static bool PythonAvailable()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("python", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            });
            if (p is null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static string? FindTestServer()
    {
        var candidates = new[]
        {
            Path.Combine(SelfBuildPaths.WorkspaceRoot, "qcp", "modules", "demo", "qcp_test_server.py"),
            Path.Combine(AppContext.BaseDirectory, "qcp_test_server.py")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var p = Path.Combine(dir.FullName, "qcp", "modules", "demo", "qcp_test_server.py");
            if (File.Exists(p)) return p;
            dir = dir.Parent;
        }
        return null;
    }

    private static void Cleanup(string name)
    {
        try
        {
            var log = Path.Combine(SelfBuildPaths.WorkspaceRoot, "logs", "qcp",
                new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()) + ".stderr.log");
            if (File.Exists(log)) File.Delete(log);
        }
        catch { }
    }

    [Fact]
    public async Task Manager_Connects_GetAllTools_Namespaced_CallTool()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        // Имя модуля БЕЗ подчёркиваний: namespaced-тул {module}_{tool} парсится по ПЕРВОМУ
        // '_' (то же ограничение, что в MCP) — '_' в имени модуля сломал бы роутинг.
        var name = "qcpmgr" + Guid.NewGuid().ToString("N")[..8];
        var manager = new QcpServerManager();
        try
        {
            var config = new QcpServerConfig
            {
                Name = name, Enabled = true, Command = "python",
                Args = { script }, ChatGuid = "mgr-test-chat"
            };
            var client = await manager.ConnectAsync(config);
            Assert.True(client.IsConnected);

            // Клиент в реестре менеджера
            Assert.True(manager.Clients.ContainsKey(name));

            // GetAllTools: namespaced {module}_{tool}
            var tools = manager.GetAllTools();
            Assert.Contains(tools, t => t.NamespacedName == $"{name}_echo");
            Assert.Contains(tools, t => t.NamespacedName == $"{name}_png");
            Assert.Contains(tools, t => t.NamespacedName == $"{name}_counter");

            // CallToolAsync по namespaced имени
            var echo = await manager.CallToolAsync($"{name}_echo", new JsonObject { ["text"] = "mgr" });
            Assert.Contains("You said: mgr", echo.Text);
            Assert.Contains("mgr-test-chat", echo.Text); // chat GUID дошёл

            var png = await manager.CallToolAsync($"{name}_png", null);
            Assert.Single(png.Binaries);
            Assert.Equal(0x89, png.Binaries[0].Data[0]); // PNG

            await manager.DisconnectAllAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task Manager_InvalidToolName_Throws()
    {
        var manager = new QcpServerManager();
        await Assert.ThrowsAsync<ArgumentException>(() =>
            manager.CallToolAsync("no-underscore", null));
    }

    [Fact]
    public async Task Manager_ModuleNameWithUnderscore_Throws()
    {
        // '_' в имени модуля ломает namespaced-роутинг — явная ошибка на коннекте.
        var manager = new QcpServerManager();
        var config = new QcpServerConfig
        {
            Name = "bad_name", Enabled = true, Command = "python", Args = { "nonexistent.py" }
        };
        var ex = await Assert.ThrowsAsync<QcpException>(() => manager.ConnectAsync(config));
        Assert.Contains("must not contain", ex.Message);
    }

    [Fact]
    public async Task StateAnnouncer_ReportsModuleStateLine()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcpann" + Guid.NewGuid().ToString("N")[..8];
        var manager = new QcpServerManager();
        // QcpStateAnnouncer читает QcpService.Instance — подставим наш менеджер.
        var originalInstance = QcpService.Instance;
        QcpService.Instance = manager;
        try
        {
            var config = new QcpServerConfig
            {
                Name = name, Enabled = true, Command = "python",
                Args = { script }
            };
            await manager.ConnectAsync(config);

            var announcer = new QcpStateAnnouncer();
            // До set_state — тишина (модуль не присылал state)
            Assert.Empty(announcer.GetAnnounces());

            await manager.CallToolAsync($"{name}_set_state", new JsonObject { ["line"] = "scene=base, objects=7" });
            // Ждём, пока read-loop обновит StateLine
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var announces = announcer.GetAnnounces();
            while (announces.Count == 0 && sw.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
                announces = announcer.GetAnnounces();
            }
            Assert.Single(announces);
            Assert.Equal("qcp:" + name, announces[0].Label);
            Assert.Equal("scene=base, objects=7", announces[0].Messages[0]);

            await manager.DisconnectAllAsync();
        }
        finally
        {
            QcpService.Instance = originalInstance;
            Cleanup(name);
        }
    }

    [Fact]
    public async Task Manager_AutoRestart_ReconnectsDeadModule()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcpar" + Guid.NewGuid().ToString("N")[..8];
        var config = new QcpServerConfig
        {
            Name = name, Enabled = true, Command = "python", Args = { script }, AutoRestart = true
        };
        var manager = new QcpServerManager(() => new[] { config });
        try
        {
            await manager.ConnectAsync(config);

            // Модуль убивает себя: транспорт мёртв, tool-вызов падает.
            await Assert.ThrowsAnyAsync<Exception>(() => manager.CallToolAsync($"{name}_crash", null));
            Assert.False(manager.Clients[name].IsUsable);

            // Supervisor-тик переподключает (AutoRestart=true) и тулы снова работают.
            var recovered = false;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed < TimeSpan.FromSeconds(20))
            {
                await manager.RunSupervisorTickAsync();
                if (manager.Clients.TryGetValue(name, out var c) && c.IsUsable)
                {
                    recovered = true;
                    break;
                }
                await Task.Delay(200);
            }
            Assert.True(recovered, "module was not auto-restarted");

            var echo = await manager.CallToolAsync($"{name}_echo", new JsonObject { ["text"] = "after-restart" });
            Assert.Contains("You said: after-restart", echo.Text);

            await manager.DisconnectAllAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task Manager_ManualDisconnect_SuppressesAutoRestart_UntilExplicitConnect()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcpstop" + Guid.NewGuid().ToString("N")[..8];
        var config = new QcpServerConfig
        {
            Name = name, Enabled = true, Command = "python", Args = { script }, AutoRestart = true
        };
        var manager = new QcpServerManager(() => new[] { config });
        try
        {
            await manager.ConnectAsync(config);
            // Ручное отключение (то, что делает агент перед ребилдом модуля).
            await manager.DisconnectAsync(name);

            // Supervisor НЕ должен воскрешать вручную отключённый модуль.
            await manager.RunSupervisorTickAsync();
            Assert.False(manager.Clients.ContainsKey(name));

            // Явное подключение (qcp_reload/UI) снимает подавление.
            await manager.ConnectAsync(config);
            Assert.True(manager.Clients.ContainsKey(name));

            await manager.DisconnectAllAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public void Config_AutoRestart_DefaultOff()
    {
        // При разработке модуль не должен восставать сам: opt-in, по умолчанию выключено.
        Assert.False(new QcpServerConfig().AutoRestart);
    }
}
