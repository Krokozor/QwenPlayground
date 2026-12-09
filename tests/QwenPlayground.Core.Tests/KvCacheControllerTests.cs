using System.Net;
using System.Text;
using QwenPlayground.Core.Inference;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// KvCacheController (manual KV-slot management for llama.cpp b10353). The contract is
/// best-effort: network errors and 4xx/5xx yield false/empty (the caller degrades without
/// the KV anchor), and ONLY our own cancellation propagates. The cancellation filter
/// (`when (cancellationToken.IsCancellationRequested)`) is the subtle part — an HttpClient
/// timeout raises TaskCanceledException with a NON-cancelled token and must NOT be treated
/// as cancellation. These tests pin that distinction (regression guard for the 2026-12 fix).
/// </summary>
public sealed class KvCacheControllerTests
{
    /// <summary>Configurable handler: the delegate decides response vs. thrown exception.</summary>
    private sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private static KvCacheController Controller(FakeHandler handler) =>
        new(() => "http://localhost:5001", handler);

    private static HttpResponseMessage Json(string payload, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };

    // ── GetSlotsAsync: parsing ──

    [Fact]
    public async Task GetSlots_ParsesSlotFields()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json(
            """
            [
              {"id":0,"is_processing":true,"n_prompt_tokens":1234,"n_prompt_tokens_cache":1000,"n_ctx":262144},
              {"id":3,"is_processing":false}
            ]
            """)));
        var controller = Controller(handler);

        var slots = await controller.GetSlotsAsync();

        Assert.Equal(2, slots.Count);
        Assert.Equal(new KvCacheController.SlotInfo(0, true, 1234, 1000, 262144), slots[0]);
        // Missing fields → null / false (not a crash).
        Assert.Equal(new KvCacheController.SlotInfo(3, false, null, null, null), slots[1]);
    }

    [Fact]
    public async Task GetSlots_EmptyArray_ReturnsEmpty()
    {
        var controller = Controller(new FakeHandler((_, _) => Task.FromResult(Json("[]"))));
        Assert.Empty(await controller.GetSlotsAsync());
    }

    // ── GetSlotsAsync: best-effort degradation ──

    [Fact]
    public async Task GetSlots_NetworkError_ReturnsEmpty_NotThrow()
    {
        var controller = Controller(new FakeHandler((_, _) =>
            throw new HttpRequestException("connection refused")));

        var slots = await controller.GetSlotsAsync(); // must NOT throw
        Assert.Empty(slots);
    }

    [Fact]
    public async Task GetSlots_ServerError_ReturnsEmpty_NotThrow()
    {
        var controller = Controller(new FakeHandler((_, _) =>
            Task.FromResult(Json("{\"error\":\"nope\"}", HttpStatusCode.InternalServerError))));

        Assert.Empty(await controller.GetSlotsAsync());
    }

    [Fact]
    public async Task GetSlots_HttpClientTimeout_ReturnsEmpty_NotThrow()
    {
        // HttpClient timeout = TaskCanceledException with a NON-cancelled caller token.
        // This is NOT our cancellation — best-effort empty, must not propagate.
        var controller = Controller(new FakeHandler((_, _) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.")));

        Assert.Empty(await controller.GetSlotsAsync());
    }

    // ── The subtle part: our cancellation MUST propagate ──

    [Fact]
    public async Task GetSlots_OurCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync(); // already cancelled — "our" cancellation

        var controller = Controller(new FakeHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested(); // mimic real HttpClient honouring the token
            return Task.FromResult(Json("[]"));
        }));

        // HttpClient wraps cancellation in TaskCanceledException (a subclass), so assert
        // the base type via ThrowsAny — the contract is "propagates, not swallowed to []".
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.GetSlotsAsync(cts.Token));
    }

    [Fact]
    public async Task SlotAction_OurCancellation_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var controller = Controller(new FakeHandler((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Json("{}"));
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.EraseSlotAsync(0, cts.Token));
    }

    // ── Slot actions (save/restore/erase): success vs. failure ──

    [Theory]
    [InlineData("save")]
    [InlineData("restore")]
    [InlineData("erase")]
    public async Task SlotAction_Success_ReturnsTrue(string action)
    {
        var controller = Controller(new FakeHandler((_, _) =>
            Task.FromResult(Json("""{"id_slot":0,"n_erased":1}"""))));

        bool ok = action switch
        {
            "save" => await controller.SaveSlotAsync(0, "main-kv.bin"),
            "restore" => await controller.RestoreSlotAsync(0, "main-kv.bin"),
            _ => await controller.EraseSlotAsync(0),
        };

        Assert.True(ok);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotImplemented)] // 501 without --slot-save-path
    [InlineData(HttpStatusCode.BadRequest)]     // 400 (slot with media, etc.)
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task SlotAction_ServerError_ReturnsFalse_NotThrow(HttpStatusCode code)
    {
        var controller = Controller(new FakeHandler((_, _) =>
            Task.FromResult(Json("{\"error\":\"slot not savable\"}", code))));

        Assert.False(await controller.EraseSlotAsync(0));
    }

    [Fact]
    public async Task SlotAction_NetworkError_ReturnsFalse_NotThrow()
    {
        var controller = Controller(new FakeHandler((_, _) =>
            throw new HttpRequestException("server unreachable")));

        Assert.False(await controller.SaveSlotAsync(0, "main-kv.bin"));
    }
}
