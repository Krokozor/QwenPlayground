using System.Text;
using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Main;
using QwenPlayground.Core.Sessions;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// subagent_status (слой 2, план 2026-11-27): диагностика живого субагента по sessionId —
/// идёт ли он сейчас (слот 3), хвост последнего сообщения, CompletionTokens vs MaxTokens,
/// незакрыт ли think, оборван ли стрим. Читает сессию с диска (без побочных эффектов).
/// На полке Subagents.
/// </summary>
[Tool("subagent_status",
    "Inspect a subagent (by session ID): is it running right now (slot 3), its last message " +
    "tail, token usage (CompletionTokens vs MaxTokens), whether its think-block is open (died " +
    "mid-thought) or the stream was aborted. Use it to diagnose a subagent that returned an " +
    "empty or suspicious report — 'what did it actually do and where did it stop?' Reads the " +
    "session from disk without side effects.",
    ToolGroup.Subagents, Order = 541)]
public sealed class SubagentStatusTool : AgentTool
{
    [ToolParameter("Session ID of the subagent to inspect (from the spawn result or subagents.md).", Required = true)]
    public string SessionId { get; set; } = string.Empty;

    public override Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var sessionId = SessionId.Trim();
        if (sessionId.Length == 0)
        {
            return Task.FromResult("subagent_status: sessionId is empty — specify which subagent to inspect.");
        }

        var main = QwenPlayground.Core.Main.Main.Instance;
        var isRunning = main?.Subagents.Current is { } c && c.SessionId == sessionId;

        SessionData? data;
        try
        {
            data = new ChatSessions().TryLoadData(sessionId);
        }
        catch (Exception exception)
        {
            return Task.FromResult($"subagent_status: failed to load session {sessionId}: {exception.Message}");
        }
        if (data is null)
        {
            return Task.FromResult($"subagent_status: subagent {sessionId} not found on disk. " +
                                   "Check subagents.md or the sessions folder for the correct ID.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Subagent {sessionId} ({data.Title}):");
        sb.AppendLine($"- Running: {(isRunning ? "yes (slot 3)" : "no")}");
        sb.AppendLine($"- Updated: {data.UpdatedAt:yyyy-MM-dd HH:mm}");
        sb.AppendLine($"- Messages: {data.Messages.Count}");

        var last = data.Messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
        if (last is not null)
        {
            var content = last.Content;
            sb.AppendLine($"- Last assistant message: {(string.IsNullOrWhiteSpace(content) ? "(empty)" : Truncate(content, 300))}");
            var gen = last.Generation;
            if (gen is not null)
            {
                sb.AppendLine($"- Tokens: Completion={gen.CompletionTokens?.ToString() ?? "?"} / Max={gen.MaxTokens?.ToString() ?? "?"}, Prompt={gen.PromptTokens?.ToString() ?? "?"}");
                sb.AppendLine($"- Think closed: {last.ThinkingClosed}");
                sb.AppendLine($"- Stream aborted: {gen.StreamAborted}");
                if (!last.ThinkingClosed)
                {
                    var reasoning = last.Reasoning ?? string.Empty;
                    if (reasoning.Length > 0)
                    {
                        sb.AppendLine($"- Reasoning tail: {Truncate(reasoning, 500)}");
                    }
                }
            }
        }
        else
        {
            sb.AppendLine("- No assistant messages yet.");
        }

        return Task.FromResult(sb.ToString());
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "…";
}
