using QwenPlayground.Core.Chat;
using QwenPlayground.Core.Main;

namespace QwenPlayground.Core.Tools.Builtins;

/// <summary>
/// subagent_continue (слой 3, план 2026-11-27): continue-ход субагента (ContinueLastAssistant)
/// — «дальше, где остановился». Для случая, когда последний ход оборвался/пустой (субагент
/// «умер посреди мысли»). На полке Subagents.
/// </summary>
[Tool("subagent_continue",
    "Continue a subagent (by session ID) from where it stopped: a ContinueLastAssistant turn " +
    "that prefills its last (possibly incomplete) response and lets it keep going. Use it when " +
    "a subagent returned an empty or cut-off report — 'it died mid-thought, keep going'. The " +
    "subagent's context is re-evaluated (no KV anchor), so this is slower than a normal turn. " +
    "Only one subagent can run at a time (single slot).",
    ToolGroup.Subagents, Order = 543)]
public sealed class SubagentContinueTool : AgentTool
{
    [ToolParameter("Session ID of the subagent to continue (from the spawn result or subagents.md).", Required = true)]
    public string SessionId { get; set; } = string.Empty;

    public override async Task<string> ExecuteAsync(ToolContext context, CancellationToken cancellationToken)
    {
        var main = QwenPlayground.Core.Main.Main.Instance;
        if (main is null)
        {
            return "subagent_continue: unavailable (composition root not initialized).";
        }
        if (main.Subagents.Continuer is null)
        {
            return "subagent_continue: unavailable (continuer not registered — UI not wired).";
        }
        return await main.Subagents.Continuer(SessionId, cancellationToken);
    }
}
