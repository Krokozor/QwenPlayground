using QwenPlayground.Core.Chat;

namespace QwenPlayground.Core.Tools;

/// <summary>
/// Индекс полок (групп) инструментов в системном промпте. Динамический по состоянию:
/// markdown-таблица | group | status | description |, где description зависит от статуса —
/// · неактивная группа — «полный промпт» группы: что это, что она делает, когда активировать;
/// · активная группа — краткое упоминание со списком тулов группы (чтобы знать, что можно
///   выгрузить через deactivate_shelf).
/// Перед таблицей — инструкция: после оценки задачи, если она требует возможностей группы,
/// активировать её через activate_shelf; когда группа перестала нуждаться — deactivate_shelf.
/// Имена тулов активной группы — из рефлексии [Tool](name, desc, group) через ToolRegistry
/// (не хардкод). Блок меняется при активации/деактивации — но это та же смена промпта, что и
/// сами тулзы (KV-кеш и так пересобирается, см. [shelf-cache] в MainViewModel).
/// ВАЖНО (решение 2026-11-05): строки — СТАТИЧЕСКИЙ контент (описание системы), а не живое
/// состояние сессии: любое изменение, пересобирающее промпт работой тулов (например,
/// csharp_track меняющий «текущий трек»), инвалидирует KV-кеш. Живое состояние (текущий
/// C#-трек) выводится в <state>-блок (полка активна, периодически / при изменении).
/// </summary>
public static class ToolGroupIndex
{
    /// <summary>
    /// «Полный промпт» неактивной группы (проза — не выводится из рефлексии): что это за
    /// группа, что она делает, когда её следует активировать. Без символов '|' (разделитель
    /// ячеек таблицы).
    /// </summary>
    private static readonly Dictionary<ToolGroup, string> InactiveDescriptions = new()
    {
        [ToolGroup.Browser] =
            "WebView2 browser — a real embedded browser you drive: navigate (URL, back, forward, reload), " +
            "click/type/hover/select/scroll via CSS selectors or coordinates (trusted CDP mode, right-click, " +
            "double-click, key modifiers like Ctrl+C), press keys, wait for elements to appear/disappear, " +
            "search page text (find where to scroll), take screenshots (viewport, full page, frame series), " +
            "extract text line-by-line, download files (saved to workspace downloads/), upload files into " +
            "forms, fetch URLs with the page's session cookies, evaluate arbitrary JS, read console and " +
            "network logs. Every action returns a screenshot, so you " +
            "see what happened. Activate when the task involves a website: web automation, scraping, " +
            "inspecting a page, verifying UI in a real browser, debugging page behavior.",

        [ToolGroup.Mcp] =
            "External MCP (Model Context Protocol) tool servers: Blender, HuggingFace, and other " +
            "third-party integrations. When activated, server tools appear as {server}_{tool} " +
            "(e.g. blender_execute_code). See the 'MCP Servers' table for connected servers. " +
            "Management tools: mcp_status (diagnostics), mcp_reload (reconnect). " +
            "Activate when you need to interact with an external application or service via MCP.",

        [ToolGroup.Intuition] =
            "Your own intuition as a tool: logprob probes of your own model (no full generation, ~1-2s, " +
            "service slot — does not touch your chat KV). intuition_choice — multiple-choice question over " +
            "options (chosen letter(s) + confidence); intuition_rating — ordinal 0-9 rating of a statement " +
            "(digit + distribution + entropy); intuition_vibe — emoji vibe distribution of a text. Activate " +
            "when you want a fast gut check / second sample among alternatives without spending a full turn.",

        [ToolGroup.Pigeon] =
            "Pigeon — a messenger for Qwens (docs/MESSANGER.md): this chat's channel on a pigeon server. " +
            "Read/write messages, @-mention other agents and the owner (a mention wakes an idle agent), " +
            "check who is online, update your public status. pigeon_connect <address> [channel] establishes " +
            "the connection (the shelf auto-activates once connected); pigeon_disconnect stops it. The " +
            "connection state is visible in the shelf table even when this shelf is inactive. Activate to " +
            "connect to a pigeon server or work in your channel.",

        [ToolGroup.CSharp] =
            "Roslyn code tools for the C# project this chat tracks: find symbols/references/callers, go to " +
            "definition, outline/class map, diagnostics, unused usings, batch reference reports, safe " +
            "rename/move of types. Tracking is per-chat: csharp_track / csharp_untrack set/clear it (stored " +
            "in the session, survives restarts); the default is the QwenPlayground solution (harness). While " +
            "this shelf is active the current target is shown in the <state> block. Activate when the task " +
            "involves C# code analysis or refactoring.",

        [ToolGroup.Desktop] =
            "Real desktop automation outside the app window: mouse (click, double/triple/right-click, move, " +
            "drag, scroll), keyboard (type, key with modifiers), full-screen and per-window screenshots, " +
            "window management (list_windows, focus_window). Activate for GUI apps outside the built-in " +
            "browser: games, native dialogs, other programs. For websites use the browser shelf instead.",

        [ToolGroup.Mail] =
            "IMAP/SMTP e-mail: check unread (mail_check), read a message (mail_read), send (mail_send), " +
            "reply (mail_reply), move between folders (mail_move), download attachments " +
            "(mail_download_attachment); mail_auth does the one-time OAuth2 login. Activate when the task " +
            "involves e-mail.",

        [ToolGroup.Console] =
            "Interactive console control (Windows ConPTY): pty_start launches a process on a pseudo-console " +
            "(a real terminal — console input via ReadConsole, 'Press any key to continue' prompts, stdin, " +
            "screen output all work), pty_send types text and special keys into it, pty_read reads new output " +
            "(per-process cursor). Processes are tracked like shell detach: log in the session folder, exit " +
            "notification. Activate when you must INTERACT with a console program: installers with prompts, " +
            "REPLs, 'press a key to continue' dialogs. For simple commands without interaction use the shell " +
            "tool; for GUI apps (mouse clicks on windows) use the desktop shelf.",

        [ToolGroup.Qcp] =
            "QCP modules — our external processes (docs/QCP.md), unlike MCP (third-party servers): " +
            "length-prefixed frames, capabilities, 0..N binary frames (renders), events that can wake you, " +
            "ambient state in the <state> block. When activated, module tools appear as {module}_{tool} " +
            "(e.g. sandbox3d_add_object). See the 'QCP Modules' table for connected modules. " +
            "Management tools: qcp_status (diagnostics), qcp_reload (reconnect), qcp_disconnect " +
            "(stop a module before rebuilding it; suppresses auto-restart). " +
            "Activate when you need to work with an internal QCP module (e.g. 3D modeling).",

        [ToolGroup.Subagents] =
            "Subagent management (the 'driver' shelf): subagent_send — send a message to a live subagent " +
            "(by session ID) and run one synchronous turn; subagent_status — inspect a subagent (running?, " +
            "token usage, think-block state); subagent_read — read the last N messages of a subagent; " +
            "subagent_continue — continue a subagent from where it stopped (ContinueLastAssistant); " +
            "subagent_todo — read a subagent's TODO list. Subagents are persistent chats on disk, " +
            "'free-floating' (no ownership): any chat can drive any subagent by session ID. " +
            "spawn_subagent (always-on) is the entry point; this shelf auto-activates on spawn " +
            "(setting SubagentShelfAutoActivate). Activate when you need to manage subagents you spawned.",
    };

    /// <summary>
    /// Блок индекса: инструкция + markdown-таблица | group | status | description |.
    /// Неактивные группы — «полный промпт» группы, активные — список тулов и подсказка
    /// деактивировать. Пусто, если нет не-core групп.
    /// </summary>
    /// <summary>
    /// MCP server info for the table (populated by App layer, passed to Core).
    /// Status: "active" (shelf on + connected), "inactive" (shelf off), "disconnected" (no connection).
    /// </summary>
    public sealed record McpServerRow(
        string Name, string Status, string Transport, string Address, int ToolCount, string Description);

    /// <summary>
    /// QCP module info for the table (docs/QCP.md). Status: "active" (shelf on + connected),
    /// "inactive" (shelf off), "disconnected" (no connection). StateLine — ambient-строка модуля.
    /// </summary>
    public sealed record QcpModuleRow(
        string Name, string Status, string Version, int ToolCount, string StateLine, string Description);

    public static string Render(IReadOnlyCollection<ToolGroup> active, ToolRegistry registry,
        IReadOnlyList<McpServerRow>? mcpServers = null,
        IReadOnlyList<QcpModuleRow>? qcpModules = null)
    {
        var groups = Enum.GetValues<ToolGroup>().Where(g => g != ToolGroup.Core).OrderBy(g => g).ToList();
        if (groups.Count == 0)
        {
            return string.Empty;
        }

        var lines = new List<string>
        {
            "# Tool groups (shelves)",
            string.Empty,
            "Tool groups are collections of tools added to your prompt on demand: the core set is always " +
            "available, the groups below are not. After evaluating the task, if it requires a group's " +
            "capability, activate that group with activate_shelf — its tools join your prompt starting next " +
            "turn. When you are done with a group, deactivate it with deactivate_shelf to free context.",
            string.Empty,
            "| group | status | description |",
            "|---|---|---|"
        };

        foreach (var g in groups)
        {
            var name = g.ToString().ToLowerInvariant();
            if (active.Contains(g))
            {
                if (g == ToolGroup.Mcp)
                {
                    // MCP shelf: concise (server tools are in the MCP Servers table below)
                    var mgmtTools = registry.DefinitionsByGroup(g)
                        .Where(d => d.Name.StartsWith("mcp_"))
                        .Select(d => d.Name).OrderBy(n => n).ToList();
                    lines.Add($"| {name} | active | MCP server tools available (see MCP Servers table). " +
                              $"Management: {string.Join(", ", mgmtTools)}. Deactivate with deactivate_shelf when done. |");
                }
                else if (g == ToolGroup.Qcp)
                {
                    // QCP shelf: concise (module tools are in the QCP Modules table below)
                    var mgmtTools = registry.DefinitionsByGroup(g)
                        .Where(d => d.Name.StartsWith("qcp_"))
                        .Select(d => d.Name).OrderBy(n => n).ToList();
                    lines.Add($"| {name} | active | QCP module tools available (see QCP Modules table). " +
                              $"Management: {string.Join(", ", mgmtTools)}. Deactivate with deactivate_shelf when done. |");
                }
                else
                {
                    var tools = registry.DefinitionsByGroup(g).Select(d => d.Name).OrderBy(n => n).ToList();
                    lines.Add($"| {name} | active | its {tools.Count} tools are in your prompt: " +
                              $"{string.Join(", ", tools)}. Deactivate with deactivate_shelf when done. |");
                }
            }
            else
            {
                var description = InactiveDescriptions.TryGetValue(g, out var d) && d.Length > 0
                    ? d
                    : "No description. Activate with activate_shelf if the task needs this group.";
                lines.Add($"| {name} | inactive | {description} |");
            }
        }

        // MCP Servers table (separate from shelves): shown when MCP servers are configured.
        if (mcpServers is { Count: > 0 })
        {
            lines.Add(string.Empty);
            lines.Add("## MCP Servers");
            lines.Add(string.Empty);
            lines.Add("| name | status | transport | address | tools | description |");
            lines.Add("|---|---|---|---|---|---|");
            foreach (var s in mcpServers)
            {
                lines.Add($"| {s.Name} | {s.Status} | {s.Transport} | {s.Address} | {s.ToolCount} | {s.Description} |");
            }
        }

        // QCP Modules table (docs/QCP.md): shown when QCP modules are configured.
        if (qcpModules is { Count: > 0 })
        {
            lines.Add(string.Empty);
            lines.Add("## QCP Modules");
            lines.Add(string.Empty);
            lines.Add("| name | status | version | tools | state | description |");
            lines.Add("|---|---|---|---|---|---|");
            foreach (var m in qcpModules)
            {
                lines.Add($"| {m.Name} | {m.Status} | {m.Version} | {m.ToolCount} | " +
                          $"{(string.IsNullOrEmpty(m.StateLine) ? "—" : m.StateLine)} | {m.Description} |");
            }
        }

        return string.Join('\n', lines);
    }
}
