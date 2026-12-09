using System.Diagnostics;
using System.Text.Json.Nodes;
using QwenPlayground.Core.Qcp;
using QwenPlayground.Core.SelfBuild;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// QCP-клиент (docs/QCP.md). Два слоя:
/// 1) Framing/envelope — чистые функции, тестируются на MemoryStream (без процесса).
/// 2) End-to-end — реальный stdio-процесс (qcp_test_server.py): handshake, tools,
///    0..N бинарных фреймов, events, ambient state.
/// </summary>
[Collection("process-integration")]
public class QcpClientTests
{
    // ── 1) Framing / envelope (без процесса) ─────────────────────────────────

    [Fact]
    public void Framing_JsonFrame_RoundTrip()
    {
        var ms = new MemoryStream();
        var env = new QcpEnvelope
        {
            Id = "msg-1",
            Type = "request",
            Name = "echo",
            Chat = "chat-guid-123",
            Payload = new JsonObject { ["text"] = "hello" }
        };
        QcpFrame.WriteJson(ms, env);

        ms.Position = 0;
        var frame = QcpFrame.ReadFrame(ms);
        Assert.NotNull(frame);
        Assert.Equal(QcpFrame.KindJson, frame!.Kind);
        Assert.NotNull(frame.Envelope);
        Assert.Equal("msg-1", frame.Envelope!.Id);
        Assert.Equal("request", frame.Envelope.Type);
        Assert.Equal("echo", frame.Envelope.Name);
        Assert.Equal("chat-guid-123", frame.Envelope.Chat);
        Assert.Equal("hello", frame.Envelope.Payload?["text"]?.GetValue<string>());
    }

    [Fact]
    public void Framing_BinFrame_RoundTrip()
    {
        var ms = new MemoryStream();
        var data = new byte[] { 1, 2, 3, 4, 5, 250, 255 };
        QcpFrame.WriteBin(ms, "bin-42", QcpFrame.MimePng, data);

        ms.Position = 0;
        var frame = QcpFrame.ReadFrame(ms);
        Assert.NotNull(frame);
        Assert.Equal(QcpFrame.KindBin, frame!.Kind);
        Assert.NotNull(frame.Bin);
        Assert.Equal("bin-42", frame.Bin!.Id);
        Assert.Equal(QcpFrame.MimePng, frame.Bin.MimeTag);
        Assert.Equal("image/png", frame.Bin.MimeType);
        Assert.Equal(data, frame.Bin.Data);
    }

    [Fact]
    public void Framing_MultipleFrames_ReadInOrder()
    {
        var ms = new MemoryStream();
        // envelope с binary_refs + 2 BIN-кадра
        var env = new QcpEnvelope
        {
            Id = "resp-1", Type = "response", Ref = "req-1", Name = "render",
            BinaryRefs = { "bin-1", "bin-2" }
        };
        QcpFrame.WriteJson(ms, env);
        QcpFrame.WriteBin(ms, "bin-1", QcpFrame.MimePng, new byte[] { 1 });
        QcpFrame.WriteBin(ms, "bin-2", QcpFrame.MimePng, new byte[] { 2 });

        ms.Position = 0;
        var f1 = QcpFrame.ReadFrame(ms);
        Assert.Equal(QcpFrame.KindJson, f1!.Kind);
        Assert.Equal(2, f1.Envelope!.BinaryRefs.Count);
        var f2 = QcpFrame.ReadFrame(ms);
        Assert.Equal(QcpFrame.KindBin, f2!.Kind);
        Assert.Equal("bin-1", f2.Bin!.Id);
        var f3 = QcpFrame.ReadFrame(ms);
        Assert.Equal(QcpFrame.KindBin, f3!.Kind);
        Assert.Equal("bin-2", f3.Bin!.Id);
        // EOF
        Assert.Null(QcpFrame.ReadFrame(ms));
    }

    [Fact]
    public void Framing_UnknownKind_Throws()
    {
        var ms = new MemoryStream();
        // заголовок с неизвестным kind=0x99 (length=0)
        ms.Write(new byte[] { 0, 0, 0, 0, 0x99 });
        ms.Position = 0;
        Assert.Throws<QcpProtocolException>(() => QcpFrame.ReadFrame(ms));
    }

    [Fact]
    public void Framing_OversizedPayload_Throws()
    {
        var ms = new MemoryStream();
        var header = new byte[QcpFrame.HeaderSize];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header, QcpFrame.MaxPayloadBytes + 1);
        header[4] = QcpFrame.KindJson;
        ms.Write(header);
        ms.Position = 0;
        var ex = Assert.Throws<QcpProtocolException>(() => QcpFrame.ReadFrame(ms));
        Assert.Contains("Frame too large", ex.Message);
    }

    [Fact]
    public void Envelope_Parse_RoundTrip()
    {
        var env = new QcpEnvelope
        {
            Id = "ev-9", Type = "event", Name = "render.ready",
            Payload = new JsonObject { ["scene"] = "base" },
            BinaryRefs = { "bin-5" }
        };
        var parsed = QcpEnvelope.Parse(env.ToJson());
        Assert.NotNull(parsed);
        Assert.Equal("ev-9", parsed!.Id);
        Assert.Equal("event", parsed.Type);
        Assert.Equal("render.ready", parsed.Name);
        Assert.Equal("base", parsed.Payload?["scene"]?.GetValue<string>());
        Assert.Equal(new[] { "bin-5" }, parsed.BinaryRefs);
    }

    [Fact]
    public void Envelope_Parse_Garbage_ReturnsNull()
    {
        Assert.Null(QcpEnvelope.Parse("not json"));
        Assert.Null(QcpEnvelope.Parse("[1,2,3]")); // не объект
    }

    // ── 2) End-to-end (реальный stdio-процесс) ───────────────────────────────

    private static bool PythonAvailable()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("python", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            });
            if (p is null) return false;
            p.WaitForExit(5000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    /// <summary>Находит qcp_test_server.py (qcp/modules/demo или подъём от BaseDirectory).</summary>
    private static string? FindTestServer()
    {
        var candidates = new[]
        {
            Path.Combine(SelfBuildPaths.WorkspaceRoot, "qcp", "modules", "demo", "qcp_test_server.py"),
            Path.Combine(AppContext.BaseDirectory, "qcp_test_server.py")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;

        // Подъём вверх от BaseDirectory до файла.
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var p = Path.Combine(dir.FullName, "qcp", "modules", "demo", "qcp_test_server.py");
            if (File.Exists(p)) return p;
            dir = dir.Parent;
        }
        return null;
    }

    private static QcpServerConfig MakeConfig(string script, string name) => new()
    {
        Name = name,
        Enabled = true,
        Command = "python",
        Args = { script },
        ChatGuid = "test-chat-guid"
    };

    [Fact]
    public async Task EndToEnd_Connects_Capabilities_Echo_Counter()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_e2e_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            Assert.True(client.IsConnected);
            Assert.NotNull(client.Capabilities);
            Assert.Equal("qcp-test", client.Capabilities!.Name);
            Assert.Contains("echo", client.Capabilities.Tools.Select(t => t.Name));
            Assert.Contains("png", client.Capabilities.Tools.Select(t => t.Name));
            // Shelf-метаданные
            Assert.NotNull(client.Capabilities.Shelf);
            Assert.NotEmpty(client.Capabilities.Shelf!.Short);
            // State management capability-gated
            Assert.NotNull(client.Capabilities.State);
            Assert.True(client.Capabilities.State!.Branchable);

            // echo
            var echo = await client.CallToolAsync("echo", new JsonObject { ["text"] = "hi" });
            Assert.Contains("You said: hi", echo.Text);
            // chat GUID дошёл до модуля
            Assert.Contains("test-chat-guid", echo.Text);
            Assert.Empty(echo.Binaries);

            // counter (состояние модуля между вызовами)
            var c1 = await client.CallToolAsync("counter", null);
            var c2 = await client.CallToolAsync("counter", null);
            Assert.Contains("count=1", c1.Text);
            Assert.Contains("count=2", c2.Text);

            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_Png_ReturnsOneBinaryFrame()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_png_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            var resp = await client.CallToolAsync("png", null);
            Assert.Single(resp.Binaries);
            var bin = resp.Binaries[0];
            Assert.Equal("bin-1", bin.Id);
            Assert.Equal(QcpFrame.MimePng, bin.MimeTag);
            Assert.Equal("image/png", bin.MimeType);
            // Валидный PNG: сигнатура \x89PNG\r\n\x1a\n
            Assert.True(bin.Data.Length > 8);
            Assert.Equal(0x89, bin.Data[0]);
            Assert.Equal(0x50, bin.Data[1]); // 'P'
            Assert.Equal(0x4E, bin.Data[2]); // 'N'
            Assert.Equal(0x47, bin.Data[3]); // 'G'
            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_MultiPng_ReturnsTwoBinaryFrames()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_multi_" + Guid.NewGuid().ToString("N")[..8];        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            var resp = await client.CallToolAsync("multi_png", null);
            Assert.Equal(2, resp.Binaries.Count);
            // Привязка по id (не по позиции)
            Assert.Contains(resp.Binaries, b => b.Id == "bin-1");
            Assert.Contains(resp.Binaries, b => b.Id == "bin-2");
            // Оба — валидные PNG
            Assert.All(resp.Binaries, b => Assert.Equal(0x89, b.Data[0]));
            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_EmitEvent_FiresEventReceived_WithBinary()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_evt_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            var evtTcs = new TaskCompletionSource<QcpEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.EventReceived += e => evtTcs.TrySetResult(e);

            var resp = await client.CallToolAsync("emit_event", null);
            Assert.Contains("event emitted", resp.Text);

            // Событие пришло (module-initiated) с бинарником
            var evt = await evtTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("test.event", evt.Envelope.Name);
            Assert.Equal("event", evt.Envelope.Type);
            Assert.Contains("hello from the module", evt.Envelope.Payload?["note"]?.GetValue<string>() ?? "");
            Assert.Single(evt.Binaries);
            Assert.Equal(0x89, evt.Binaries[0].Data[0]); // PNG
            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_SetState_UpdatesStateLine()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_st_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            Assert.Null(client.StateLine);
            await client.CallToolAsync("set_state", new JsonObject { ["line"] = "scene=base, objects=3" });
            // StateLine обновляется read-loop'ом (асинхронно) — ждём коротко.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (client.StateLine is null && sw.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(20);
            Assert.Equal("scene=base, objects=3", client.StateLine);
            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_ReverseQuery_ModuleAsksHarness()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_q_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            // Reverse query: harness отвечает на query модуля (docs/QCP.md §12).
            client.QueryHandler = (qname, payload) =>
            {
                var result = qname switch
                {
                    "chat.status" => new JsonObject { ["busy"] = false },
                    "chat.focused" => new JsonObject { ["sessionId"] = "test-session", ["busy"] = false },
                    _ => new JsonObject { ["error"] = "unknown" }
                };
                return Task.FromResult<System.Text.Json.Nodes.JsonNode?>(result);
            };
            await client.InitializeAsync();

            // Модуль спрашивает chat.status → harness отвечает {busy:false}
            var status = await client.CallToolAsync("query_chat", new JsonObject { ["name"] = "chat.status" });
            Assert.Contains("chat.status", status.Text);
            Assert.Contains("\"busy\": false", status.Text);

            // chat.focused → {sessionId, busy}
            var focused = await client.CallToolAsync("query_chat", new JsonObject { ["name"] = "chat.focused" });
            Assert.Contains("test-session", focused.Text);

            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_EarlyBin_ArrivesBeforeEnvelope_AttachedById()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_early_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            // Модуль шлёт BIN раньше envelope: клиент должен буферизовать и привязать по id.
            var resp = await client.CallToolAsync("early_bin", null);
            Assert.Contains("bin sent before envelope", resp.Text);
            Assert.Single(resp.Binaries);
            Assert.Equal("bin-early", resp.Binaries[0].Id);
            Assert.Equal(0x89, resp.Binaries[0].Data[0]); // PNG

            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    [Fact]
    public async Task EndToEnd_BadStatePayload_DoesNotKillConnection()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        var name = "qcp_bad_" + Guid.NewGuid().ToString("N")[..8];
        QcpClient? client = null;
        try
        {
            client = new QcpClient(MakeConfig(script, name));
            await client.InitializeAsync();

            // Некорректный payload (line=12345) не должен ронять read-loop.
            var bad = await client.CallToolAsync("bad_state", null);
            Assert.Contains("bad state sent", bad.Text);

            // Соединение живо: следующий вызов отвечает.
            var echo = await client.CallToolAsync("echo", new JsonObject { ["text"] = "after-bad" });
            Assert.Contains("You said: after-bad", echo.Text);
            // Плохой state не записался (StateLine остаётся null или прежним).
            Assert.Null(client.StateLine);

            await client.DisposeAsync();
        }
        finally
        {
            Cleanup(name);
        }
    }

    // ── 3) TCP-транспорт (config.Url = tcp://host:port, QCP.md §2.1) ─────────

    [Fact]
    public async Task Tcp_InvalidUrl_Throws()
    {
        // Битый URL — явная ошибка на коннекте, а не зависание/тихий брак.
        var client = new QcpClient(new QcpServerConfig { Name = "qcp_badurl", Url = "tcp://nope" });
        await Assert.ThrowsAsync<QcpException>(() => client.InitializeAsync());
        await client.DisposeAsync();
    }

    [Fact]
    public async Task EndToEnd_TcpTransport_Handshake_Echo_Png()
    {
        if (!PythonAvailable()) return;
        var script = FindTestServer();
        if (script is null) return;

        // Модуль в TCP listen-режиме (порт 0 → ОС назначит свободный).
        var psi = new ProcessStartInfo("python", $"\"{script}\" --tcp 0")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        using var proc = Process.Start(psi)!;
        try
        {
            var port = await ReadTcpListeningPortAsync(proc);
            Assert.True(port > 0, "модуль не сообщил TCP-LISTENING порт");

            var client = new QcpClient(new QcpServerConfig
            {
                Name = "qcp_tcp_" + Guid.NewGuid().ToString("N")[..8],
                Enabled = true,
                Url = $"tcp://127.0.0.1:{port}",
                ChatGuid = "test-chat-guid"
            });
            await client.InitializeAsync();

            Assert.True(client.IsConnected);
            Assert.True(client.IsUsable);
            Assert.Equal("qcp-test", client.Capabilities!.Name);

            // echo по TCP (+ chat GUID доехал)
            var echo = await client.CallToolAsync("echo", new JsonObject { ["text"] = "tcp-hello" });
            Assert.Contains("You said: tcp-hello", echo.Text);
            Assert.Contains("test-chat-guid", echo.Text);

            // Бинарный фрейм по TCP (PNG) — length-prefixed кадры на сокете.
            var png = await client.CallToolAsync("png", null);
            Assert.Single(png.Binaries);
            Assert.Equal(0x89, png.Binaries[0].Data[0]);

            await client.DisposeAsync();
            Assert.False(client.IsUsable);
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    /// <summary>Ждём строку 'TCP-LISTENING &lt;port&gt;' в stderr модуля (10 с).</summary>
    private static async Task<int> ReadTcpListeningPortAsync(Process proc)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!cts.IsCancellationRequested)
        {
            string? line;
            try { line = await proc.StandardError.ReadLineAsync(cts.Token); }
            catch { break; }
            if (line is null) break;
            const string prefix = "TCP-LISTENING ";
            if (line.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(line[prefix.Length..].Trim(), out var port))
                return port;
        }
        return -1;
    }

    [Fact]
    public async Task Dispose_Twice_DoesNotThrow()
    {
        // Повторный shutdown (dispose дважды) — no-op, а не ObjectDisposedException.
        var client = new QcpClient(new QcpServerConfig { Name = "qcp_dispose_twice", Command = "does-not-exist" });
        await client.DisposeAsync();
        await client.DisposeAsync();
    }

    private static void Cleanup(string name)
    {
        try
        {
            var log = Path.Combine(SelfBuildPaths.WorkspaceRoot, "logs", "qcp",
                Sanitize(name) + ".stderr.log");
            if (File.Exists(log)) File.Delete(log);
        }
        catch { }
    }

    private static string Sanitize(string s)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(s.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }
}
