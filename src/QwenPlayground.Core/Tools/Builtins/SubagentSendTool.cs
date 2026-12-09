using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Main;
using QwenPlayground.Core.Subagents;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// subagent_send (слой 2, план 2026-11-27): отправить сообщение ЖИВОМУ субагенту по
/// sessionId, синхронно провести его ход, вернуть отчёт. Субагенты — персистентные чаты
/// на диске, «свободно плавающие» (без ownership): любой чат может вести любого субагента.
/// БЕЗ KV-якоря (пересчёт main — шум). На полке Subagents (auto-активируется при спавне).
/// </summary>
[Tool("subagent_send",
    "Send a message to a live subagent (by session ID) and run one synchronous turn: the " +
    "subagent processes your message with its tools and returns its report as this tool's " +
    "answer. Use it to continue the conversation with a subagent you spawned earlier " +
    "(refine the task, ask a follow-up, redirect it). The subagent is a persistent chat on " +
    "disk — it does not die, you just drive it turn by turn. Only one subagent can run at a " +
    "time (single slot), so if one is already running this refuses. The subagent cannot see " +
    "your context — include everything it needs in the message.",
    ToolGroup.Subagents, Order = 540)]
public sealed class SubagentSendTool : AgentTool
{
    [ToolParameter("Session ID of the subagent to send the message to (from the spawn result or subagents.md).", Required = true)]
    public string SessionId { get; set; } = string.Empty;

    [ToolParameter("The message to send to the subagent: a complete instruction — what to do, what context it needs, what counts as the result.", Required = true)]
    public string Message { get; set; } = string.Empty;

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var main = QwenPlayground.Core.Main.Main.Instance;
        if (main is null)
        {
            return "subagent_send: unavailable (composition root not initialized).";
        }
        if (main.Subagents.Sender is null)
        {
            return "subagent_send: unavailable (sender not registered — UI not wired).";
        }
        var report = await main.Subagents.Sender(SessionId, Message, cancellationToken);
        return report;
    }
}
