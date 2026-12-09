using System.Net;
using System.Text;
using QwenPlayground.Core.Inference;
using QwenPlayground.Core.Templates;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// Qwen4 + llama.cpp стрипает спец-токены из `content`; клиент восстанавливает raw-вывод из
/// output token-ids (return_tokens + /detokenize). Аддитивно: `Text`=`content`, `RawText`=raw.
/// </summary>
public sealed class RawReconstructionTests
{
    private sealed class RoutingHandler(Func<HttpRequestMessage, string, HttpResponseMessage> route) : HttpMessageHandler
    {
        public List<(string Path, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.RequestUri!.AbsolutePath, body));
            return route(request, body);
        }
    }

    private static HttpResponseMessage Json(string s) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(s, Encoding.UTF8, "application/json")
    };

    [Fact]
    public async Task CompleteAsync_ReconstructsRaw_FromOutputTokens()
    {
        // Qwen4: content стрипнут (нет </think>/<tool_call>), ids есть.
        var handler = new RoutingHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("detokenize")
                ? Json("""{"content":"The user says hi.\n</think>\n\n<tool_call>\n<function=shell>\n<parameter=command>\nls\n</parameter>\n</function>\n</tool_call><|im_end|>"}""")
                : Json("""{"content":"The user says hi.\n\n<function=shell>\n<parameter=command>\nls\n</parameter>\n</function>\n","tokens":[1,2,3,4],"tokens_evaluated":9,"tokens_predicted":4}"""));
        using var client = new LlmCompletionClient("http://localhost", handler);

        var result = await client.CompleteAsync("prompt", new GenerationOptions());

        Assert.DoesNotContain("<tool_call>", result.Text);          // Text = stripped content (семантика не изменена)
        Assert.NotNull(result.RawText);
        Assert.Contains("</think>", result.RawText);                // raw восстановлен
        Assert.Contains("<tool_call>", result.RawText);
        Assert.Contains("</tool_call>", result.RawText);
        Assert.Contains("<|im_end|>", result.RawText);
        Assert.Equal(new[] { 1, 2, 3, 4 }, result.RawTokens);

        // request asked for tokens + reconstruction called /detokenize
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("completion") && r.Body.Contains("\"return_tokens\":true"));
        Assert.Contains(handler.Requests, r => r.Path.EndsWith("detokenize"));

        // raw парсится QwenOutputParser
        var msg = QwenOutputParser.ParseAssistant(result.RawText!, ChatFormat.Qwen4);
        Assert.Equal("The user says hi.", msg.Reasoning);
        Assert.True(msg.ThinkingClosed);
        var call = Assert.Single(msg.ToolCalls!);
        Assert.Equal("shell", call.Name);
        Assert.Equal("ls", call.Arguments["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task CompleteAsync_NoTokens_FallsBackToContent()
    {
        var handler = new RoutingHandler((_, _) => Json("""{"content":"plain","tokens_evaluated":1,"tokens_predicted":1}"""));
        using var client = new LlmCompletionClient("http://localhost", handler);

        var result = await client.CompleteAsync("prompt", new GenerationOptions());

        Assert.Equal("plain", result.Text);
        Assert.Equal("plain", result.RawText);          // fallback
        Assert.Null(result.RawTokens);                  // нет ids
        Assert.DoesNotContain(handler.Requests, r => r.Path.EndsWith("detokenize"));
    }

    [Fact]
    public async Task StreamAsync_AccumulatesOutputTokens_AndGetLastRawText()
    {
        // llama.cpp стандарт: каждый чанк содержит только НОВЫЙ токен.
        // Strata в финальном чанке (stop:true) дублирует ВСЕ токены - клиент их пропускает.
        const string sse =
            "data: {\"content\":\"The user says hi.\\n\",\"tokens\":[760],\"tokens_predicted\":1}\n\n" +
            "data: {\"content\":\"\",\"tokens\":[248069],\"tokens_predicted\":2}\n\n" +   // </think> стрипнут из content
            "data: {\"content\":\"\",\"tokens\":[248058],\"tokens_predicted\":3}\n\n" +   // <tool_call>
            "data: {\"content\":\"\",\"tokens\":[760,248069,248058,248046],\"tokens_predicted\":4,\"stop\":true}\n\n";  // Strata дублирует все токены
        var handler = new RoutingHandler((req, _) =>
            req.RequestUri!.AbsolutePath.EndsWith("detokenize")
                ? Json("""{"content":"The user says hi.\n</think><tool_call><|im_end|>"}""")
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") });
        using var client = new LlmCompletionClient("http://localhost", handler);

        var sb = new StringBuilder();
        await foreach (var chunk in client.StreamAsync("prompt", new GenerationOptions()))
            sb.Append(chunk);

        // видимый стрим — content; стрипнутые маркеры только в raw-реконструкции
        Assert.Equal("The user says hi.\n", sb.ToString());
        // Клиент пропускает токены из финального чанка (stop:true) чтобы избежать дубликата
        Assert.Equal(new[] { 760, 248069, 248058 }, client.LastOutputTokens);

        var raw = await client.GetLastRawTextAsync();
        Assert.NotNull(raw);
        Assert.Contains("</think>", raw);
        Assert.Contains("<tool_call>", raw);
        Assert.Contains("<|im_end|>", raw);
    }

    [Fact]
    public async Task GetLastRawTextAsync_Null_WhenNoTokens()
    {
        var handler = new RoutingHandler((_, _) => Json("""{"content":"x","tokens_evaluated":1,"tokens_predicted":1}"""));
        using var client = new LlmCompletionClient("http://localhost", handler);
        Assert.Null(await client.GetLastRawTextAsync());
    }

    [Fact]
    public async Task CountTokensAsync_RequestsParseSpecial()
    {
        var handler = new RoutingHandler((_, _) => Json("""{"tokens":[1,2,3,4]}"""));
        using var client = new LlmCompletionClient("http://localhost", handler);

        var n = await client.CountTokensAsync("<|im_end|><think></think>");

        Assert.Equal(4, n);
        var req = Assert.Single(handler.Requests);
        Assert.EndsWith("tokenize", req.Path);
        Assert.Contains("\"add_special\":false", req.Body);
        Assert.Contains("\"parse_special\":true", req.Body);
    }

    [Fact]
    public void CompletionResult_AdditiveFields_BackwardCompatible()
    {
        var r = new CompletionResult("t", null);
        Assert.Null(r.RawText);
        Assert.Null(r.RawTokens);
        Assert.Equal("t", r.Text);
    }
}
