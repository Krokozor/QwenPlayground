namespace QwenPlayground.Core.Inference;

public sealed record TokenUsage(int? PromptTokens, int? CompletionTokens);

/// <summary>
/// Результат /completion.
/// <para><b>Text</b> — строка <c>content</c>, как её отдал сервер (llama.cpp стрипает спец-токены
/// <c>&lt;/think&gt;</c>, <c>&lt;tool_call&gt;</c>, <c>&lt;|im_end|&gt;</c>… из <c>content</c> на Qwen4; на Qwen3.8 не стрипает).
/// Не меняем семантику для существующих потребителей.</para>
/// <para><b>RawText</b> — восстановленный полный raw-вывод модели (спец-токены вернули через
/// <c>/detokenize</c> по output token-id); null — сервер не отдал токены. Для парсинга
/// (<c>QwenOutputParser</c>) предпочитать <c>RawText ?? Text</c>.</para>
/// <para><b>RawTokens</b> — ids сгенерированных токенов (llama.cpp <c>return_tokens</c>); null — нет.</para>
/// </summary>
public sealed record CompletionResult(
    string Text,
    TokenUsage? Usage,
    string? RawText = null,
    IReadOnlyList<int>? RawTokens = null);
