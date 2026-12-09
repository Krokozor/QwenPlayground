using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Crash;

namespace QwenPlayground.Core.Inference;

/// <summary>
/// Клиент к llama.cpp-подобному серверу: нативный /completion (legacy) + /tokenize.
/// Нативный эндпоинт выбран сознательно: только он принимает объектный prompt
/// {prompt_string, multimodal_data} — фундамент мультимодальности (см. QwenMultimodalTest).
/// Ответ: content + tokens_evaluated/tokens_predicted; стриминг — SSE-стиль (data: {...}).
///
/// HttpClient общий на весь процесс (<see cref="SharedHttp"/>) — свой клиент на
/// каждый запуск агента плодит сокеты, а в оркестраторе запусков много.
/// BaseAddress у общего клиента выставить нельзя, поэтому адрес собирается из
/// _baseAddress при каждом запросе. Свой HttpMessageHandler можно передать
/// в тестах — тогда клиент owned и Dispose его закрывает.
///
/// TODO(развитие): вынести за интерфейс IInferenceBackend, когда появится второй
/// провайдер (OpenAI-compatible chat API и т.п.). См. refactoring.md, backlog.
/// </summary>
public sealed class LlmCompletionClient : ICompletionSource
{
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _baseAddress;

    public TokenUsage? LastUsage { get; private set; }

    /// <inheritdoc cref="ICompletionSource.LastStreamAborted"/>
    public bool LastStreamAborted { get; private set; }

    // ids сгенерированных токенов последнего ответа/стрима (llama.cpp return_tokens).
    private readonly List<int> _lastOutputTokens = new();

    /// <summary>ids вывода последнего ответа/стрима (return_tokens); пусто — сервер не отдал.</summary>
    public IReadOnlyList<int> LastOutputTokens => _lastOutputTokens;

    public LlmCompletionClient(string baseAddress, HttpMessageHandler? handler = null)
    {
        _baseAddress = baseAddress.TrimEnd('/');
        if (handler is null)
        {
            _http = SharedHttp;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsHttp = true;
        }
    }

    private string Url(string path) => $"{_baseAddress}/{path}";

    public async Task<CompletionResult> CompleteAsync(string prompt, GenerationOptions options, CancellationToken cancellationToken = default)
    {
        DiagnosticsLog.Log($"LLM: POST /completion begin (prompt {prompt.Length} chars, max_tokens={options.MaxTokens})");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Usage от предыдущего запроса не должен пережить текущий: при падении здесь
        // наружу торчали бы чужие токены (AgentLoop читает LastUsage после каждого вызова).
        LastUsage = null;
        using var content = BuildContent(prompt, options, stream: false);
        // Нативный /completion (legacy): ответ — {content, tokens_evaluated, tokens_predicted, ...}.
        using var response = await _http.PostAsync(Url("completion"), content, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var text = root.TryGetProperty("content", out var contentElement)
            ? contentElement.GetString() ?? string.Empty
            : string.Empty;
        // output token-ids (return_tokens): спец-токены, стрипнутые из content, восстановим через /detokenize.
        _lastOutputTokens.Clear();
        if (root.TryGetProperty("tokens", out var tokEl) && tokEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var t in tokEl.EnumerateArray())
            {
                if (t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var id)) _lastOutputTokens.Add(id);
            }
        }
        LastUsage = ParseNativeUsage(root);
        var rawText = await ReconstructRawAsync(text, cancellationToken);
        DiagnosticsLog.Log($"LLM: POST /completion done ({sw.ElapsedMilliseconds}ms, {text.Length} chars, tokens={LastUsage?.PromptTokens}/{LastUsage?.CompletionTokens})");
        return new CompletionResult(text, LastUsage, rawText, _lastOutputTokens.Count > 0 ? _lastOutputTokens.ToArray() : null);
    }

    public async IAsyncEnumerable<string> StreamAsync(
        string prompt,
        GenerationOptions options,
        IReadOnlyList<string>? multimodalData = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        DiagnosticsLog.Log($"LLM: POST /completion (stream) begin (prompt {prompt.Length} chars, max_tokens={options.MaxTokens}, multimodal={multimodalData?.Count ?? 0})");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var chunkCount = 0;
        var totalChars = 0;
        LastUsage = null;
        LastStreamAborted = false;
        // Нативный /completion (legacy) стримит в SSE-стиле: каждая строка «data: {...}»,
        // чанки разделены пустой строкой. Поля чанка: content, tokens_evaluated,
        // tokens_predicted, stop (true на последнем). Формат подтверждён живым пробом
        // (QwenMultimodalTest/probe_stream_format.py).
        using var request = new HttpRequestMessage(HttpMethod.Post, Url("completion"))
        {
            Content = BuildContent(prompt, options, stream: true, multimodalData)
        };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        var sawStop = false;
        _lastOutputTokens.Clear();
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                continue;
            }
            var data = line["data:".Length..].Trim();
            if (data.Length == 0)
            {
                continue;
            }
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(data);
            }
            catch (JsonException)
            {
                // Обрыв строки/мусор от прокси не должны убивать генерацию посреди стрима:
                // пропускаем битый чанк, продолжаем читать поток.
                continue;
            }
            using (document)
            {
                var root = document.RootElement;
                var usage = ParseNativeUsage(root);
                if (usage is not null)
                {
                    LastUsage = usage;
                }
                
                // Проверяем есть ли stop:true в этом чанке
                var isFinalChunk = root.TryGetProperty("stop", out var stopEl) && stopEl.ValueKind == JsonValueKind.True;
                
                // output token-ids per chunk (return_tokens in streaming too).
                // llama.cpp стандарт: каждый чанк содержит только НОВЫЙ токен.
                // ВАЖНО: Strata в финальном чанке (stop:true) дублирует ВСЕ токены - пропускаем его.
                if (!isFinalChunk && root.TryGetProperty("tokens", out var tokEl) && tokEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tokEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var id)) 
                        {
                            _lastOutputTokens.Add(id);
                        }
                    }
                }
                if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                {
                    var text = content.GetString();
                    if (!string.IsNullOrEmpty(text))
                    {
                        chunkCount++;
                        totalChars += text.Length;
                        yield return text;
                    }
                }
                if (root.TryGetProperty("stop", out var stop) && stop.ValueKind == JsonValueKind.True)
                {
                    sawStop = true;
                    DiagnosticsLog.Log($"LLM: POST /completion (stream) done ({sw.ElapsedMilliseconds}ms, {totalChars} chars, {chunkCount} chunks, tokens={LastUsage?.PromptTokens}/{LastUsage?.CompletionTokens})");
                    yield break;
                }
            }
        }
        // EOF без stop:true — сервер закрыл поток досрочно (крах/таймаут/перезапуск).
        // Для вызывающего это раньше выглядело как штатное завершение: частичный ответ
        // (вплоть до незакрытого tool-call) уходил в обработку как обычный результат.
        LastStreamAborted = !sawStop;
        DiagnosticsLog.Log($"LLM: POST /completion (stream) ABORTED — no stop marker ({sw.ElapsedMilliseconds}ms, {totalChars} chars, {chunkCount} chunks)");
    }

    /// <summary>
    /// 400 с сигнатурой переполнения контекста → <see cref="ContextOverflowException"/>
    /// (оркестратор хода: принудительная компакция + 1 retry). Остальные 400 — обычный
    /// EnsureSuccessStatusCode (HttpRequestException наружу).
    /// </summary>
    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.BadRequest)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (ContextOverflowException.IsContextOverflowBody(body))
            {
                DiagnosticsLog.Log($"LLM: 400 context overflow: {TruncateForLog(body)}");
                throw new ContextOverflowException(TruncateForLog(body));
            }
            DiagnosticsLog.Log($"LLM: 400 (not context overflow — propagating): {TruncateForLog(body)}");
        }
        response.EnsureSuccessStatusCode();
    }

    private static string TruncateForLog(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";

    public async Task<int?> CountTokensAsync(string text, CancellationToken cancellationToken = default)
    {
        DiagnosticsLog.Log($"LLM: POST /tokenize begin (text {text.Length} chars)");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // add_special: false — считаем ровно то, что уйдёт в /completion (сырой рендер
            // промпта уже содержит спецтокены как текст; BOS/шаблон сервер добавит сам при евале).
            // add_special:false + parse_special:true — спец-токены (<|im_end|>, <think>, <tool_call>, …)
            // в rendered-промпте считаются как control-токены, как при реальном /completion.
            using var content = JsonContent(new JsonObject { ["content"] = text, ["add_special"] = false, ["parse_special"] = true });
            using var response = await _http.PostAsync(Url("tokenize"), content, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (document.RootElement.TryGetProperty("tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Array)
                {
                    var count = tokens.GetArrayLength();
                    DiagnosticsLog.Log($"LLM: POST /tokenize done ({sw.ElapsedMilliseconds}ms, tokens={count})");
                    return count;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw; // отмена не должна уходить во второй запрос и маскироваться под «сервер молчит»
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or TimeoutException)
        {
            // «Сервер молчит» (сеть/разбор) — деградируем до null; остальное (OOM, баги) — наружу.
        }

        try
        {
            using var content = JsonContent(new JsonObject { ["prompt"] = text, ["add_special"] = false });
            using var response = await _http.PostAsync(Url("api/extra/tokencount"), content, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                if (document.RootElement.TryGetProperty("value", out var value))
                {
                    var count = value.GetInt32();
                    DiagnosticsLog.Log($"LLM: POST /api/extra/tokencount done ({sw.ElapsedMilliseconds}ms, tokens={count})");
                    return count;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or TimeoutException)
        {
            // второй endpoint тоже молчит — null; остальное наружу.
        }

        DiagnosticsLog.Log($"LLM: POST /tokenize done ({sw.ElapsedMilliseconds}ms, result=null)");
        return null;
    }

    /// <summary>
    /// <summary>
    /// Восстановить raw-вывод из output token-ids через /detokenize; null — токенов нет / ошибка.
    /// </summary>
    public async Task<string?> GetLastRawTextAsync(CancellationToken cancellationToken = default)
    {
        return _lastOutputTokens.Count == 0 ? null : await DetokenizeAsync(_lastOutputTokens, cancellationToken);
    }

    private async Task<string> ReconstructRawAsync(string fallback, CancellationToken cancellationToken)
    {
        if (_lastOutputTokens.Count == 0) return fallback;
        var s = await DetokenizeAsync(_lastOutputTokens, cancellationToken);
        return string.IsNullOrEmpty(s) ? fallback : s;
    }

    private async Task<string?> DetokenizeAsync(IReadOnlyList<int> ids, CancellationToken cancellationToken)
    {
        try
        {
            var arr = new JsonArray();
            foreach (var id in ids) arr.Add(id);
            using var content = JsonContent(new JsonObject { ["tokens"] = arr });
            using var response = await _http.PostAsync(Url("detokenize"), content, cancellationToken);
            if (!response.IsSuccessStatusCode) return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.TryGetProperty("content", out var s) ? s.GetString() : null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException or TimeoutException)
        {
            DiagnosticsLog.Log($"LLM: /detokenize failed — raw reconstruction skipped: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Парсинг нативного /completion (legacy): tokens_evaluated (промпт) / tokens_predicted
    /// (генерация) → TokenUsage. В стриминге каждое чанк несёт актуальные значения.
    /// </summary>
    private static TokenUsage? ParseNativeUsage(JsonElement root)
    {
        int? promptTokens = root.TryGetProperty("tokens_evaluated", out var prompt) && prompt.ValueKind == JsonValueKind.Number
            ? prompt.GetInt32() : null;
        int? completionTokens = root.TryGetProperty("tokens_predicted", out var completion) && completion.ValueKind == JsonValueKind.Number
            ? completion.GetInt32() : null;
        return promptTokens is null && completionTokens is null ? null : new TokenUsage(promptTokens, completionTokens);
    }

    private static StringContent JsonContent(JsonObject body) =>
        new(body.ToJsonString(), Encoding.UTF8, "application/json");

    private static StringContent BuildContent(string prompt, GenerationOptions options, bool stream, IReadOnlyList<string>? multimodalData = null)
    {
        var stop = new JsonArray();
        foreach (var token in options.Stop)
        {
            stop.Add(token);
        }

        // Нативный llama.cpp /completion (legacy): n_predict вместо max_tokens.
        // Мультимодальность: если есть multimodal_data — prompt объектный {prompt_string,
        // multimodal_data} (base64 1:1 с маркерами в prompt_string), иначе строка.
        // См. QwenMultimodalTest/findings.md.
        JsonNode promptNode;
        if (multimodalData is { Count: > 0 })
        {
            var mmArray = new JsonArray();
            foreach (var b64 in multimodalData)
            {
                mmArray.Add(b64);
            }
            promptNode = new JsonObject
            {
                ["prompt_string"] = prompt,
                ["multimodal_data"] = mmArray
            };
        }
        else
        {
            promptNode = prompt;
        }

        var body = new JsonObject
        {
            ["prompt"] = promptNode,
            ["n_predict"] = options.MaxTokens,
            ["temperature"] = options.Temperature,
            ["top_p"] = options.TopP,
            ["top_k"] = options.TopK,
            ["min_p"] = options.MinP,
            ["repeat_penalty"] = options.RepeatPenalty,
            ["stop"] = stop,
            ["stream"] = stream,
            // return_tokens: output token-ids (спец-токены, стрипнутые из content, восстановим /detokenize).
            ["return_tokens"] = true
        };
        if (options.Seed is { } seed)
        {
            body["seed"] = seed;
        }
        // Пиннинг слота (см. SlotAllocation): main → 0, окна → 1/2, субагент → 3, пробы → 4.
        // null — сервер выбирает сам (LRU).
        if (options.IdSlot is { } idSlot)
        {
            body["id_slot"] = idSlot;
            // SlotUsageTracker.Record — в AgentLoop (клиент не знает сессию-владельца;
            // фаза 3, план 2026-09-28).
        }

        return JsonContent(body);
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
