namespace QwenPlayground.Core.Templates;

/// <summary>
/// Дескриптор формата чата: единый источник правды для отличий разметки Qwen3.8 и Qwen4.
/// Рендер (<see cref="QwenChatTemplate"/>) и парсер (<see cref="QwenOutputParser"/>) берут
/// отсюда все маркеры, инструкцию effort и tools-секцию — ветвлений по формату в коде нет.
///
/// Отличия форматов:
/// - tool-результат: Qwen3.8 — tool_response-блок внутри user, Qwen4 — роль "tool";
/// - system: Qwen3.8 — длинная effort-инструкция, Qwen4 — короткая строка "Reasoning effort is set to X.";
/// - tools-секция: разный заголовок/инструкция/пример под разметку каждого формата.
///
/// NB про спец-токены (проверено на llama.cpp-бэкенде): маркеры <think>, </think>, <tool_call>,
/// </tool_call>, <|im_end|> — спец-токены в ОБЕИХ моделях; но llama.cpp стрипает их из `content`
/// строки/стрима на Qwen4 и НЕ стрипает на Qwen3.8. <function=, <parameter=, </parameter>, </function>,
/// <tool_response> — обычный текст. Поэтому клиент восстанавливает raw из output token-ids
/// (return_tokens + /detokenize, см. LlmCompletionClient.GetLastRawTextAsync) и парсит QwenOutputParser
/// по raw, а не по content. Различия спец-токенов в строке вывода закрываются этим, а не ветвлением.
///
/// Общее (не зависит от формата): im_start/im_end, vision/image-пады, state-блок,
/// аннотация &lt;id=N&gt;, медиа-маркеры, IMPORTANT-заметки, сериализация тулов.
///
/// Мышление ВСЕГДА включено и ВСЕГДА сохраняется (решение владельца): effort "off" не
/// поддерживается, preserve_thinking всегда true. Усилие — 3 уровня (XHigh/Medium/Low),
/// маппинг имён под формат: Medium → "medium" (Qwen3.8) / "high" (Qwen4).
/// </summary>
public sealed class ChatFormat
{
    /// <summary>Имя формата (для настройки и UI): "qwen38" / "qwen4".</summary>
    public required string Name { get; init; }

    /// <summary>Открывающий маркер блока размышлений.</summary>
    public required string ThinkOpen { get; init; }

    /// <summary>Закрывающий маркер блока размышлений.</summary>
    public required string ThinkClose { get; init; }

    /// <summary>Открывающий маркер блока вызова функции.</summary>
    public required string ToolCallOpen { get; init; }

    /// <summary>Закрывающий маркер блока вызова функции.</summary>
    public required string ToolCallClose { get; init; }

    /// <summary>
    /// Рендер tool-результата: true — отдельная роль "tool" (Qwen4),
    /// false — tool_response-блок внутри user-сообщения (Qwen3.8).
    /// </summary>
    public required bool ToolResultsUseRole { get; init; }

    /// <summary>Инструкция effort для системного блока (зависит от формата и уровня).</summary>
    public required Func<ReasoningEffort, string> EffortInstruction { get; init; }

    /// <summary>Tools-секция: текст до списка инструментов (заканчивается открывающим тегом).</summary>
    public required string ToolsIntro { get; init; }

    /// <summary>Tools-секция: закрывающий тег и инструкция формата вызова.</summary>
    public required string ToolsOutro { get; init; }

    /// <summary>Tools-секция: пример вызова функции в разметке формата.</summary>
    public required string ToolsExample { get; init; }

    /// <summary>Stop-токены инференса.</summary>
    public required IReadOnlyList<string> StopTokens { get; init; }

    /// <summary>
    /// true — system content и IMPORTANT склеиваются в первый system-блок (Qwen3.8-стиль).
    /// false — первый system-блок только effort+tools, а system content/заметки отдельным
    /// system-сообщением вторым блоком (Qwen4-стиль, как в оригинальном jinja).
    /// </summary>
    public required bool MergeSystemContent { get; init; }

    /// <summary>
    /// Формат блока важных напоминаний: true — XML &lt;IMPORTANT&gt;...&lt;/IMPORTANT&gt; (Qwen3.8),
    /// false — markdown-заголовок "# Important" (Qwen4, в стиле остальных блоков).
    /// </summary>
    public required bool ImportantAsXml { get; init; }

    /// <summary>
    /// Класть ли правила tool-calls в IMPORTANT-блок. Для Qwen4 правила формата вызова уже
    /// описаны в tools-секции, поэтому в Important их не дублируем.
    /// </summary>
    public required bool ToolRulesInImportant { get; init; }

    // ---- Qwen3.8: длинные effort-инструкции эталонного шаблона (Medium — без инструкции) ----
    private const string Qwen38XHigh = "Reasoning effort is set to xhigh. Please think carefully through the task, validate key assumptions, consider plausible alternatives, and prioritize correctness, consistency, and clarity in the final answer.";
    private const string Qwen38Low = "Reasoning effort is set to low. Keep your thinking brief and focused, moving directly to the conclusion without unnecessary elaboration.";

    /// <summary>Qwen3.8 — текущий формат (эталон: assets/chat_template_qwen38.jinja).</summary>
    public static readonly ChatFormat Qwen38 = new()
    {
        Name = "qwen38",
        ThinkOpen = QwenSpecialTokens.ThinkStart,
        ThinkClose = QwenSpecialTokens.ThinkEnd,
        ToolCallOpen = QwenSpecialTokens.ToolCallStart,
        ToolCallClose = QwenSpecialTokens.ToolCallEnd,
        ToolResultsUseRole = false,
        EffortInstruction = effort => effort switch
        {
            ReasoningEffort.XHigh => Qwen38XHigh,
            ReasoningEffort.Low => Qwen38Low,
            _ => string.Empty,
        },
        ToolsIntro = "# Tools\n\nYou have access to the following functions:\n\n" + QwenSpecialTokens.ToolsListStart,
        ToolsOutro = QwenSpecialTokens.ToolsListEnd + "\n\nIf you choose to call a function ONLY reply in the following format with NO suffix:\n\n",
        ToolsExample = QwenSpecialTokens.ToolCallStart + "\n"
            + QwenSpecialTokens.FunctionStart("example_function_name") + "\n"
            + QwenSpecialTokens.ParameterStart("example_parameter_1") + "\n"
            + "value_1\n"
            + QwenSpecialTokens.ParameterEnd + "\n"
            + QwenSpecialTokens.ParameterStart("example_parameter_2") + "\n"
            + "This is the value for the second parameter\nthat can span\nmultiple lines\n"
            + QwenSpecialTokens.ParameterEnd + "\n"
            + QwenSpecialTokens.FunctionEnd + "\n"
            + QwenSpecialTokens.ToolCallEnd + "\n\n",
        StopTokens = [QwenSpecialTokens.ImEnd, QwenSpecialTokens.EndOfText],
        MergeSystemContent = true,
        ImportantAsXml = true,
        ToolRulesInImportant = true,
    };

    /// <summary>Qwen4 — новый формат (эталон: assets/chat_template_qwen40.jinja).</summary>
    public static readonly ChatFormat Qwen4 = new()
    {
        Name = "qwen4",
        ThinkOpen = QwenSpecialTokens.ThinkStart,
        ThinkClose = QwenSpecialTokens.ThinkEnd,
        ToolCallOpen = QwenSpecialTokens.ToolCallStart,
        ToolCallClose = QwenSpecialTokens.ToolCallEnd,
        ToolResultsUseRole = true,
        EffortInstruction = effort => "Reasoning effort is set to " + EffortName(effort) + ".",
        ToolsIntro = "# Tools\n\nYou may call one or more functions to assist with the user query.\n\nYou are provided with function signatures within "
            + QwenSpecialTokens.ToolsListStart + QwenSpecialTokens.ToolsListEnd + " XML tags:\n" + QwenSpecialTokens.ToolsListStart,
        ToolsOutro = QwenSpecialTokens.ToolsListEnd + "\n\nIf you choose to call a function, use exactly this format:\n",
        ToolsExample = QwenSpecialTokens.ToolCallStart + "\n"
            + QwenSpecialTokens.FunctionStart("{function-name}") + "\n"
            + QwenSpecialTokens.ParameterStart("{parameter-name}") + "\n"
            + "{parameter-value}\n"
            + QwenSpecialTokens.ParameterEnd + "\n"
            + QwenSpecialTokens.FunctionEnd + "\n"
            + QwenSpecialTokens.ToolCallEnd,
        StopTokens = [QwenSpecialTokens.ImEnd, QwenSpecialTokens.EndOfText],
        MergeSystemContent = false,
        ImportantAsXml = false,
        ToolRulesInImportant = false,
    };

    /// <summary>Имя уровня effort в строке Qwen4 (Medium → high; у Qwen4 нет уровня medium).</summary>
    private static string EffortName(ReasoningEffort effort) => effort switch
    {
        ReasoningEffort.XHigh => "xhigh",
        ReasoningEffort.Medium => "high",
        ReasoningEffort.Low => "low",
        _ => throw new ArgumentOutOfRangeException(nameof(effort)),
    };

    /// <summary>Формат по умолчанию — Qwen3.8 (обратная совместимость).</summary>
    public static ChatFormat Default => Qwen38;

    /// <summary>Формат по имени (из настройки). Неизвестное/null → <see cref="Default"/>.</summary>
    public static ChatFormat FromName(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "qwen4" or "4" => Qwen4,
        "qwen38" or "3.8" or "38" or "3_8" => Qwen38,
        _ => Default,
    };
}
