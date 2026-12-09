using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Settings;
using QwenPlayground.Core.Tools;

namespace QwenPlayground.Core.Qcp;

/// <summary>
/// QCP management tools (shelf "qcp"). Зеркало MCP-тулов (mcp_status/mcp_reload):
/// диагностика подключённых модулей и (пере)подключение.
/// </summary>

[Tool("qcp_status",
    "List all connected QCP modules (our external processes, docs/QCP.md) and their tools. " +
    "Shows module name, version, tool count, ambient state line, and stderr diagnostics. " +
    "Use for diagnostics: check if a module is connected, how many tools it exposes, its current state.",
    ToolGroup.Qcp)]
public sealed class QcpStatusTool : AgentTool
{
    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var manager = QcpService.Instance;
        if (manager is null)
            return Task.FromResult("QCP service not initialized.");

        var clients = manager.Clients;
        if (clients.Count == 0)
            return Task.FromResult("No QCP modules connected.");

        var sb = new System.Text.StringBuilder();
        foreach (var (name, client) in clients)
        {
            var caps = client.Capabilities;
            sb.AppendLine($"🔌 {name} (v{caps?.Version ?? "?"}) — {caps?.Tools.Count ?? 0} tools" +
                          (client.IsUsable ? "" : " [not usable]"));
            if (client.StateLine is { Length: > 0 } state)
                sb.AppendLine($"   state: {state}");
            if (caps?.Events is { Count: > 0 } events)
                sb.AppendLine($"   events: {string.Join(", ", events.Select(e => e.Name + (e.Wake ? " (wake)" : "")))}");
            if (client.StderrLineCount > 0 || client.StderrLogPath is not null)
                sb.AppendLine($"   stderr: {client.StderrLineCount} line(s)" +
                    (client.StderrLogPath is not null ? $" → {client.StderrLogPath}" : ""));
        }
        return Task.FromResult(sb.ToString().TrimEnd());
    }
}

[Tool("qcp_reload",
    "Re-read QCP module settings and (re)connect all enabled modules (existing connections are " +
    "restarted; disabled/removed modules are disconnected). Use after adding/editing QCP modules " +
    "in settings.json, or to bring back a module stopped with qcp_disconnect.",
    ToolGroup.Qcp)]
public sealed class QcpReloadTool : AgentTool
{
    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var manager = QcpService.Instance;
        if (manager is null)
            return "QCP service not initialized.";

        var settings = AppSettings.Get();
        var enabled = settings.QcpModules.Where(s => s.Enabled).ToList();

        // Disconnect ALL existing modules (config may have changed)
        var current = manager.Clients;
        foreach (var name in current.Keys.ToList())
        {
            await manager.DisconnectAsync(name);
        }

        // Connect all enabled modules fresh
        var connected = new List<string>();
        var failed = new List<string>();
        foreach (var config in enabled)
        {
            try
            {
                await manager.ConnectAsync(config, cancellationToken);
                connected.Add(config.Name);
            }
            catch (Exception ex)
            {
                failed.Add($"{config.Name}: {ex.Message}");
            }
        }

        var result = new System.Text.StringBuilder();
        var allClients = manager.Clients;
        result.AppendLine($"QCP modules: {allClients.Count} connected.");
        foreach (var (name, client) in allClients)
        {
            result.AppendLine($"  🔌 {name} — {client.Capabilities?.Tools.Count ?? 0} tools" +
                (client.StateLine is { Length: > 0 } s ? $" (state: {s})" : ""));
        }
        if (connected.Count > 0) result.AppendLine($"Newly connected: {string.Join(", ", connected)}");
        if (failed.Count > 0) result.AppendLine($"Failed: {string.Join("; ", failed)}");

        // Re-register QCP tools in the tool registry (names/schemas may have changed).
        try
        {
            if (QcpService.ReRegisterTools is { } reRegister)
            {
                reRegister();
            }
            else
            {
                result.AppendLine("WARNING: no UI re-registration hook — tools NOT re-registered.");
            }
        }
        catch (Exception ex)
        {
            result.AppendLine($"WARNING: QCP tool re-registration failed: {ex.Message}");
        }

        return result.ToString().TrimEnd();
    }
}

[Tool("qcp_disconnect",
    "Disconnect one QCP module: stop its process and SUPPRESS auto-restart until an explicit " +
    "qcp_reload/connect. Use before rebuilding a module (the build needs the file unlocked and " +
    "an AutoRestart module must not resurrect itself mid-build).",
    ToolGroup.Qcp)]
public sealed class QcpDisconnectTool : AgentTool
{
    [ToolParameter("Module name from the QCP Modules table (e.g. sandbox3d).", Required = true)]
    public string Module { get; set; } = string.Empty;

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var manager = QcpService.Instance;
        if (manager is null)
            return "QCP service not initialized.";

        var name = Module.Trim();
        if (name.Length == 0)
            return "Error: module name is required.";

        var wasConnected = manager.Clients.ContainsKey(name);
        await manager.DisconnectAsync(name);
        return wasConnected
            ? $"QCP module '{name}' disconnected. Auto-restart suppressed until qcp_reload."
            : $"QCP module '{name}' was not connected; auto-restart suppressed until qcp_reload.";
    }
}
