using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Remote.Module;

/// <summary>
/// The remote module's WebUI (R5): a small HttpListener server (separate port from the QCP TCP
/// transport) serving a single-page dashboard — live screen preview, status panel, and the audit
/// log. Mirrors the demo module's --webui approach (HttpListener + HTML) but the content is a
/// control dashboard, not a protocol wire-view.
///
/// Endpoints:
///   GET  /                → the dashboard HTML (embedded webui.html resource)
///   GET  /api/status      → JSON: host/os/user/uptime/pid/ports/pty count/screen/audit path
///   GET  /api/screenshot  → image/png of the virtual desktop (Windows-only; 501 otherwise)
///   GET  /api/audit?limit → JSON array of recent audit-log entries
///   GET  /api/gate        → JSON: QCP server state, active connections, event log (R6a)
///   POST /api/activate    → start the QCP server {token?, save?} (R6a manual activation)
///   POST /api/deactivate  → stop the QCP server and close all connections (R6a)
///
/// Security: bound to 127.0.0.1/localhost only — this is the OWNER's local console (open by
/// decision; what happens inside the user's machine is the user's question). The QCP channel
/// itself is gated by manual activation + token (R6a, GateService). The screenshot endpoint
/// exposes the screen, so this must never be tunnelled without a token (R6b).
/// </summary>
public sealed class WebUiServer
{
    private readonly HttpListener _listener;
    private readonly GateService _gate;
    private readonly TunnelService? _tunnel;
    private readonly int _webuiPort;
    private readonly DateTime _startedAt = DateTime.Now;
    private static readonly byte[]? HtmlPage = LoadHtml();

    /// <param name="webuiPort">HTTP port for the dashboard.</param>
    /// <param name="gate">The QCP server gate (R6a): the console activates/deactivates the server and shows connections.</param>
    /// <param name="tunnel">Optional Cloudflare tunnel manager (R6b): the console shows the public URL and can start/stop it.</param>
    public WebUiServer(int webuiPort, GateService gate, TunnelService? tunnel = null)
    {
        _webuiPort = webuiPort;
        _gate = gate;
        _tunnel = tunnel;
        _listener = new HttpListener();
        _listener.Prefixes.Add($"http://127.0.0.1:{webuiPort}/");
        _listener.Prefixes.Add($"http://localhost:{webuiPort}/");
    }

    /// <summary>Start listening (background). Throws if the port is unavailable.</summary>
    public void Start()
    {
        _listener.Start();
        _ = Task.Run(RunLoop);
        Console.Error.WriteLine($"[remote] WebUI listening on http://127.0.0.1:{_webuiPort}/");
    }

    private async Task RunLoop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch
            {
                break; // listener stopped
            }
            // Each request on the thread pool (screenshot capture is synchronous and can be slow).
            _ = Task.Run(() => HandleRequest(ctx));
        }
    }

    private void HandleRequest(HttpListenerContext ctx)
    {
        try
        {
            // Host guard (bughunt iter-2 H3): this listener is the OWNER's console on 127.0.0.1.
            // Without a Host check, a DNS-rebinding attack (evil.com → 127.0.0.1) lets a foreign
            // page read EVERY GET endpoint same-origin — including /api/gate's clear-text token
            // and the screen. Only this machine's loopback names may address the console.
            if (!IsTrustedHost(ctx.Request.Headers["Host"], _webuiPort))
            {
                RespondJson(ctx, 403, new { ok = false, error = "untrusted Host header (DNS-rebinding guard)" });
                return;
            }

            var path = ctx.Request.Url?.AbsolutePath ?? "/";

            switch (path)
            {
                case "/":
                case "/index.html":
                    ServeHtml(ctx);
                    break;
                case "/api/status":
                    ServeStatus(ctx);
                    break;
                case "/api/screenshot":
                    ServeScreenshot(ctx);
                    break;
                case "/api/audit":
                    ServeAudit(ctx);
                    break;
                case "/api/gate":
                    ServeGate(ctx);
                    break;
                case "/api/activate":
                    ServeActivate(ctx);
                    break;
                case "/api/deactivate":
                    ServeDeactivate(ctx);
                    break;
                case "/api/tunnel":
                    ServeTunnel(ctx);
                    break;
                case "/api/tunnel/start":
                    ServeTunnelStart(ctx);
                    break;
                case "/api/tunnel/stop":
                    ServeTunnelStop(ctx);
                    break;
                default:
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[remote] WebUI error on {ctx.Request.Url}: {ex.Message}");
            try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { /* best effort */ }
        }
    }

    // ── Endpoints ─────────────────────────────────────────────────────────────────────

    private static void ServeHtml(HttpListenerContext ctx)
    {
        if (HtmlPage is null)
        {
            ctx.Response.StatusCode = 500;
            ctx.Response.Close();
            return;
        }
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.OutputStream.Write(HtmlPage, 0, HtmlPage.Length);
        ctx.Response.Close();
    }

    private void ServeStatus(HttpListenerContext ctx)
    {
        object? screen = null;
        if (DesktopControl.IsSupported)
        {
            var (x, y, w, h) = DesktopControl.GetVirtualScreenBounds();
            screen = new { x, y, width = w, height = h };
        }

        var status = new
        {
            host = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            user = Environment.UserName,
            uptimeSec = (int)(DateTime.Now - _startedAt).TotalSeconds,
            pid = Environment.ProcessId,
            qcpPort = _gate.ActualPort, // the REAL bound port (--port 0 → OS-assigned; M3)
            webuiPort = _webuiPort,
            ptySessions = PtySessions.Count,
            auditPath = AuditLog.LogFilePath,
            screen,
        };

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(status);
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.OutputStream.Write(json, 0, json.Length);
        ctx.Response.Close();
    }

    private static void ServeScreenshot(HttpListenerContext ctx)
    {
        if (!DesktopControl.IsSupported)
        {
            ctx.Response.StatusCode = 501; // desktop capture is Windows-only
            ctx.Response.Close();
            return;
        }
        byte[] png = DesktopControl.ScreenshotPng();
        ctx.Response.ContentType = "image/png";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.OutputStream.Write(png, 0, png.Length);
        ctx.Response.Close();
    }

    private static void ServeAudit(HttpListenerContext ctx)
    {
        int limit = Limits.AuditDefaultLimit;
        var query = ctx.Request.Url?.Query;
        if (!string.IsNullOrEmpty(query))
        {
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = pair.Split('=', 2);
                if (kv.Length == 2 && kv[0] == "limit" && int.TryParse(kv[1], out var l))
                    limit = Math.Clamp(l, 1, Limits.AuditMaxLimit);
            }
        }

        var entries = ReadAudit(limit);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(entries);
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.OutputStream.Write(json, 0, json.Length);
        ctx.Response.Close();
    }

    // ── Gate control (R6a) ─────────────────────────────────────────────────────────────

    /// <summary>GET /api/gate — server state, active connections, event log (the "Управление" tab).</summary>
    private void ServeGate(HttpListenerContext ctx)
    {
        RespondJson(ctx, 200, _gate.GetState());
    }

    /// <summary>POST /api/activate {token?, save?} — start the QCP server (the owner's manual activation).</summary>
    private void ServeActivate(HttpListenerContext ctx)
    {
        if (!IsPost(ctx)) { RespondJson(ctx, 405, new { ok = false, error = "use POST" }); return; }
        if (!IsTrustedBrowserPost(ctx)) return; // CSRF guard (S1): 403 already sent

        string? token = null;
        bool save = false;
        try
        {
            // Body cap (bughunt iter-3 L10): the activate body is tiny ({token, save}); read at
            // most 1 MB and refuse anything larger (ContentLength64 can also be -1 for chunked).
            const int maxBody = 1024 * 1024;
            if (ctx.Request.ContentLength64 > maxBody)
            {
                RespondJson(ctx, 400, new { ok = false, error = $"body too large (max {maxBody} bytes)" });
                return;
            }
            using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
            var bodySb = new StringBuilder();
            char[] buf = new char[8192];
            int read;
            while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            {
                bodySb.Append(buf, 0, read);
                if (bodySb.Length > maxBody)
                {
                    RespondJson(ctx, 400, new { ok = false, error = $"body too large (max {maxBody} bytes)" });
                    return;
                }
            }
            var body = bodySb.ToString();
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    RespondJson(ctx, 400, new { ok = false, error = "body must be a JSON object" });
                    return;
                }
                if (doc.RootElement.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String)
                    token = t.GetString();
                if (doc.RootElement.TryGetProperty("save", out var s) && s.ValueKind == JsonValueKind.True)
                    save = true;
            }
        }
        catch (JsonException)
        {
            // Malformed body: refuse instead of silently activating with free entry (S1).
            RespondJson(ctx, 400, new { ok = false, error = "malformed JSON body" });
            return;
        }

        var (ok, error) = _gate.Activate(token, save);
        RespondJson(ctx, 200, new { ok, error });
    }

    /// <summary>POST /api/deactivate — stop the QCP server and close all connections.</summary>
    private void ServeDeactivate(HttpListenerContext ctx)
    {
        if (!IsPost(ctx)) { RespondJson(ctx, 405, new { ok = false, error = "use POST" }); return; }
        if (!IsTrustedBrowserPost(ctx)) return; // CSRF guard (S1)
        var (ok, error) = _gate.Deactivate();
        RespondJson(ctx, 200, new { ok, error });
    }

    // ── Tunnel control (R6b) ──

    /// <summary>GET /api/tunnel — Cloudflare tunnel state + public URL (WebUI polling).</summary>
    private void ServeTunnel(HttpListenerContext ctx)
    {
        if (_tunnel is null)
        {
            RespondJson(ctx, 200, new { enabled = false, running = false, url = (string?)null, status = "disabled" });
            return;
        }
        RespondJson(ctx, 200, new { enabled = true, running = _tunnel.IsRunning, url = _tunnel.Url, status = _tunnel.Status });
    }

    /// <summary>POST /api/tunnel/start — spawn cloudflared (no-op if --tunnel wasn't given).</summary>
    private void ServeTunnelStart(HttpListenerContext ctx)
    {
        if (!IsPost(ctx)) { RespondJson(ctx, 405, new { ok = false, error = "use POST" }); return; }
        if (!IsTrustedBrowserPost(ctx)) return; // CSRF guard (S1)
        if (_tunnel is null) { RespondJson(ctx, 200, new { ok = false, error = "tunnel not enabled (start the module with --tunnel)" }); return; }
        var (ok, error) = _tunnel.Start();
        RespondJson(ctx, 200, new { ok, error });
    }

    /// <summary>POST /api/tunnel/stop — kill cloudflared (the public URL dies with it).</summary>
    private void ServeTunnelStop(HttpListenerContext ctx)
    {
        if (!IsPost(ctx)) { RespondJson(ctx, 405, new { ok = false, error = "use POST" }); return; }
        if (!IsTrustedBrowserPost(ctx)) return; // CSRF guard (S1)
        _tunnel?.Stop();
        RespondJson(ctx, 200, new { ok = true, error = (string?)null });
    }

    private static bool IsPost(HttpListenerContext ctx) =>
        string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CSRF guard (S1) for state-changing POST endpoints. Two checks:
    ///   - Origin: browsers send it on cross-origin requests; if present it must be this
    ///     machine's WebUI (127.0.0.1/localhost on our port). A foreign page (e.g. evil.com
    ///     form-POSTing to the owner's console) is refused.
    ///   - Content-Type: a body may only arrive as application/json. A cross-origin form POST
    ///     (text/plain / urlencoded — the only types a browser can send without a preflight)
    ///     is refused; bodyless requests (no Content-Type) are fine.
    /// Sends 403 itself and returns false when the request is untrusted.
    /// </summary>
    private bool IsTrustedBrowserPost(HttpListenerContext ctx)
    {
        if (IsTrustedBrowserPost(ctx.Request.Headers["Origin"], ctx.Request.ContentType, _webuiPort))
            return true;
        RespondJson(ctx, 403, new { ok = false, error = "untrusted origin or content type (CSRF guard)" });
        return false;
    }

    /// <summary>Pure decision logic of <see cref="IsTrustedBrowserPost"/> (separated for tests).</summary>
    internal static bool IsTrustedBrowserPost(string? origin, string? contentType, int webuiPort)
    {
        if (!string.IsNullOrEmpty(origin))
        {
            var expected1 = $"http://127.0.0.1:{webuiPort}";
            var expected2 = $"http://localhost:{webuiPort}";
            if (!string.Equals(origin, expected1, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(origin, expected2, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        if (!string.IsNullOrEmpty(contentType) &&
            !contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    /// <summary>
    /// Pure decision logic of the Host guard (bughunt iter-2 H3): accept only Host headers that
    /// address this machine's loopback on our port — <c>127.0.0.1:{port}</c>,
    /// <c>localhost:{port}</c>, <c>[::1]:{port}</c> (and the port-less HTTP/1.0 forms). Anything
    /// else (e.g. <c>evil.com</c> after DNS rebinding) is refused with 403.
    /// </summary>
    internal static bool IsTrustedHost(string? host, int webuiPort)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var h = host.Trim();
        string portSuffix = $":{webuiPort}";
        // Browsers always send the port for non-default ports; HTTP/1.0 clients may omit it.
        return string.Equals(h, $"127.0.0.1{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(h, $"localhost{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(h, $"[::1]{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(h, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(h, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(h, "[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private static void RespondJson(HttpListenerContext ctx, int status, object body)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(body);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.Headers["Cache-Control"] = "no-store";
        ctx.Response.OutputStream.Write(json, 0, json.Length);
        ctx.Response.Close();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────

    /// <summary>Parse the last <paramref name="limit"/> audit-log lines into {time, kind, tool, detail}.</summary>
    private static List<object> ReadAudit(int limit)
    {
        var result = new List<object>();
        try
        {
            var path = AuditLog.LogFilePath;
            if (!File.Exists(path)) return result;

            string[] lines;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                // Read the tail efficiently for large logs (audit is append-only).
                const int tailBytes = Limits.AuditTailBytes;
                if (fs.Length <= tailBytes)
                {
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    lines = sr.ReadToEnd().Split('\n');
                }
                else
                {
                    fs.Seek(-tailBytes, SeekOrigin.End);
                    // Bughunt iter-3 (minor): the byte BEFORE the tail decides whether the first
                    // tail line is partial. If it is '\n', the tail starts exactly at a line
                    // boundary — discarding it would silently drop a valid entry.
                    bool atLineStart = false;
                    if (fs.Position > 0)
                    {
                        fs.Seek(-1, SeekOrigin.Current);
                        atLineStart = fs.ReadByte() == '\n';
                    }
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    if (!atLineStart) sr.ReadToEnd(); // discard the partial first line
                    lines = sr.ReadToEnd().Split('\n');
                }
            }

            foreach (var raw in lines.Reverse())
            {
                if (result.Count >= limit) break;
                var line = raw.TrimEnd('\r');
                if (string.IsNullOrWhiteSpace(line)) continue;

                // Format: "timestamp | kind | tool | detail" (detail may itself contain " | ").
                var parts = line.Split(" | ", 4);
                if (parts.Length < 3) continue;
                result.Add(new
                {
                    time = parts[0].Trim(),
                    kind = parts[1].Trim(),
                    tool = parts[2].Trim(),
                    detail = parts.Length >= 4 ? parts[3].Trim() : "",
                });
            }
        }
        catch
        {
            // Audit read is best-effort; return what we have.
        }
        return result;
    }

    private static byte[]? LoadHtml()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("webui.html");
            if (stream is null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}