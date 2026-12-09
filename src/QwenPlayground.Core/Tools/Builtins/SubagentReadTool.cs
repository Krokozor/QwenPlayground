using System.Text;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Sessions;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// subagent_read (слой 3, план 2026-11-27): прочитать последние N сообщений субагента по
/// sessionId — процесс работы, а не только финальный отчёт. Читает сессию с диска (без
/// побочных эффектов). На полке Subagents.
/// </summary>
[Tool("subagent_read",
    "Read the last N messages of a subagent (by session ID): the process of its work, not " +
    "just the final report. Use it to see what the subagent actually did — which tools it " +
    "called, what it found, where it got stuck. Reads the session from disk without side " +
    "effects. Default: last 5 messages.",
    ToolGroup.Subagents, Order = 542)]
public sealed class SubagentReadTool : AgentTool
{
    [ToolParameter("Session ID of the subagent to read (from the spawn result or subagents.md).", Required = true)]
    public string SessionId { get; set; } = string.Empty;

    [ToolParameter("Number of messages to read (default 5).", Required = false)]
    public int Last { get; set; } = 5;

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var sessionId = SessionId.Trim();
        if (sessionId.Length == 0)
        {
            return Task.FromResult("subagent_read: sessionId is empty — specify which subagent to read.");
        }
        if (Last < 1)
        {
            Last = 5;
        }

        SessionData? data;
        try
        {
            data = new ChatSessions().TryLoadData(sessionId);
        }
        catch (Exception exception)
        {
            return Task.FromResult($"subagent_read: failed to load session {sessionId}: {exception.Message}");
        }
        if (data is null)
        {
            return Task.FromResult($"subagent_read: subagent {sessionId} not found on disk. " +
                                   "Check subagents.md or the sessions folder for the correct ID.");
        }

        var messages = data.Messages;
        if (messages.Count == 0)
        {
            return Task.FromResult($"subagent_read: subagent {sessionId} has no messages.");
        }

        var start = Math.Max(0, messages.Count - Last);
        var sb = new StringBuilder();
        sb.AppendLine($"Subagent {sessionId} — last {Math.Min(Last, messages.Count)} of {messages.Count} messages:");
        sb.AppendLine();
        for (var i = start; i < messages.Count; i++)
        {
            var m = messages[i];
            sb.AppendLine($"--- [{i + 1}] {m.Role} (id={m.Id}) ---");
            var content = m.Content;
            if (string.IsNullOrWhiteSpace(content))
            {
                content = "(empty)";
            }
            else if (content.Length > 500)
            {
                content = content[..500] + "…";
            }
            sb.AppendLine(content);
            if (m.Reasoning is { Length: > 0 })
            {
                var reasoning = m.Reasoning.Length > 300 ? m.Reasoning[^300..] : m.Reasoning;
                sb.AppendLine($"[reasoning tail: {reasoning}]");
            }
            if (m.ToolCalls is { Count: > 0 })
            {
                sb.AppendLine($"[tool calls: {string.Join(", ", m.ToolCalls.Select(tc => tc.Name))}]");
            }
            sb.AppendLine();
        }
        return Task.FromResult(sb.ToString());
    }
}
