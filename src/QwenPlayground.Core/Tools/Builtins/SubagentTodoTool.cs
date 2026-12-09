using System.Text;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Sessions;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// subagent_todo (слой 4, план 2026-11-27): прочитать TODO-список субагента по sessionId —
/// его текущие цели/задачи. Читает TODO.json из каталога сессии (без побочных эффектов).
/// На полке Subagents. Для правки — subagent_send (сообщение субагенту).
/// </summary>
[Tool("subagent_todo",
    "Read the TODO list of a subagent (by session ID): its current goals/tasks. Use it to see " +
    "what the subagent is working on and what's left. Reads TODO.json from the session folder " +
    "without side effects. To modify the TODO, send a message to the subagent (subagent_send).",
    ToolGroup.Subagents, Order = 544)]
public sealed class SubagentTodoTool : AgentTool
{
    [ToolParameter("Session ID of the subagent to read the TODO of (from the spawn result or subagents.md).", Required = true)]
    public string SessionId { get; set; } = string.Empty;

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var sessionId = SessionId.Trim();
        if (sessionId.Length == 0)
        {
            return Task.FromResult("subagent_todo: sessionId is empty — specify which subagent to read the TODO of.");
        }

        var sessionDir = Path.Combine(ChatSessions.Root, sessionId);
        var store = new TodoStore(sessionDir);
        var list = store.Load();
        if (list is null || list.Items.Count == 0)
        {
            return Task.FromResult($"subagent_todo: subagent {sessionId} has no TODO list.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Subagent {sessionId} — TODO ({list.Items.Count} items, updated {list.UpdatedAt:yyyy-MM-dd HH:mm} by {list.LastModifiedBy}):");
        for (var i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            sb.AppendLine($"{i + 1}. {(item.Done ? "[x]" : "[ ]")} {item.Text}");
        }
        return Task.FromResult(sb.ToString());
    }
}
