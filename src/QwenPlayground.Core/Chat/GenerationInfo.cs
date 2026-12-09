namespace QwenPlayground.Core.Chat;

public sealed class GenerationInfo
{
    public required string Prompt { get; init; }
    public string RawOutput { get; set; } = string.Empty;
    public int? PromptTokens { get; set; }
    public int? CompletionTokens { get; set; }

    /// <summary>
    /// Потолок генерации этого хода (n_predict / max_tokens). Диагностика «утопился в
    /// лимите»: CompletionTokens ≈ MaxTokens + пустой Content / незакрытый think.
    /// </summary>
    public int? MaxTokens { get; set; }

    /// <summary>
    /// true — стрим этого хода закончился без stop-маркера (сервер закрыл поток досрочно):
    /// RawOutput может быть неполным (вплоть до незакрытого tool-call). Диагностика:
    /// крах/таймаут/перезапуск llama.cpp, а не «модель так ответила».
    /// </summary>
    public bool StreamAborted { get; set; }
}
