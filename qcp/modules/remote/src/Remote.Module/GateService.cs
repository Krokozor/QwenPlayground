using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using Remote.Module.Protocol;

namespace Remote.Module;

/// <summary>One active QCP connection (shown in the WebUI "connections" panel).</summary>
public sealed class ConnectionInfo
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Peer { get; }
    public DateTime ConnectedAt { get; } = DateTime.Now;

    /// <summary>Chat GUID from the first request envelope (null until the first request).</summary>
    public string? Chat { get; set; }

    /// <summary>"tcp" or "ws" — which transport carried this connection (WebUI panel).</summary>
    public string Transport { get; }

    /// <summary>Tears the connection down (TcpClient.Close for tcp, WebSocket.Dispose for ws).</summary>
    internal Action Close { get; }

    public ConnectionInfo(string peer, string transport, Action close)
    {
        Peer = peer;
        Transport = transport;
        Close = close;
    }
}

/// <summary>One entry of the gate event log (activation, connections, rejections…).</summary>
public sealed record GateEvent(DateTime Time, string Kind, string Detail);

/// <summary>
/// The QCP server gate (R6a security model, owner-approved): the module's WebUI console is
/// ALWAYS up, but the QCP server starts only on the user's explicit command — manual activation
/// from the WebUI ("Управление" tab), or at startup via <c>--autostart on</c> (dev convenience).
/// The user watches who connects and when, and can deactivate at any time (rotate the token,
/// switch to free entry).
///
/// The gate owns TWO listeners, both up/down together:
///   - TCP  (_port,  default 8766) — the harness connects directly (localhost / LAN dev);
///   - WS   (_wsPort, default 8768) — bound to 127.0.0.1 only, meant to be reached through a
///     Cloudflare quick tunnel (R6b): cloudflared on this machine forwards the public wss:// URL
///     to here. WS is kept on a SEPARATE port from the WebUI so the tunnel exposes ONLY QCP
///     (token-gated), never the screen/audit console.
///
/// Responsibilities:
///   - listener lifecycle (a fresh listener per activation — TcpListener/HttpListener are not restartable),
///   - per-connection handshake: token check via RemoteModule.HandshakeAsync (auth frame),
///   - active-connection tracking + an in-memory event log (WebUI polls GET /api/gate),
///   - persisted token (ModuleConfig) when the user asks to remember it.
///
/// Deactivation closes BOTH listeners AND all active connections (the owner may want to rotate
/// the key immediately). The harness sees the socket close and marks the module disconnected.
/// </summary>
public sealed class GateService
{
    private readonly string _host;
    private readonly int _port;
    private readonly int _wsPort;

    private readonly object _stateLock = new();
    private TcpListener? _listener;
    private HttpListener? _wsListener;
    private CancellationTokenSource? _cts;
    private string? _token;        // token the RUNNING server requires (null = free entry)
    private string _defaultToken;  // WebUI prefill: --token flag ?? saved config ?? last activated

    private readonly ConcurrentDictionary<Guid, ConnectionInfo> _connections = new();
    private readonly List<GateEvent> _events = new();
    private readonly object _eventsLock = new();

    public GateService(string host, int port, int wsPort, bool autoStart, string? defaultToken)
    {
        _host = host;
        _port = port;
        _wsPort = wsPort;
        AutoStart = autoStart;
        _defaultToken = defaultToken ?? "";
    }

    /// <summary>Whether the server auto-starts at launch (--autostart on).</summary>
    public bool AutoStart { get; }

    /// <summary>The configured QCP TCP port (known even while stopped).</summary>
    public int Port => _port;

    /// <summary>
    /// The port the TCP listener is ACTUALLY bound to. Differs from <see cref="Port"/> when
    /// started with <c>--port 0</c> (OS-assigned): the real endpoint is read from the live
    /// listener, so the WebUI/status can show it (bughunt iter-2 M3: --port 0 used to be a
    /// dead feature — nothing ever revealed the assigned port). Falls back to the configured
    /// port while the server is stopped.
    /// </summary>
    public int ActualPort
    {
        get
        {
            lock (_stateLock)
                return _listener is null ? _port : ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        }
    }

    /// <summary>The configured QCP WebSocket port (0 = WS disabled; known even while stopped).</summary>
    public int WsPort => _wsPort;

    /// <summary>Whether the QCP server is currently listening.</summary>
    public bool IsListening
    {
        get { lock (_stateLock) return _listener is not null; }
    }

    /// <summary>
    /// Start the QCP server (TCP + WS). <paramref name="token"/> null/empty = free entry (every
    /// connection accepted and logged). <paramref name="saveToken"/> persists the token to
    /// ModuleConfig ("запомнить токен" in the WebUI); an empty token with save=true CLEARS it.
    /// </summary>
    public (bool Ok, string? Error) Activate(string? token, bool saveToken)
    {
        lock (_stateLock)
        {
            if (_listener is not null)
                return (false, "server is already active");

            TcpListener listener;
            try
            {
                listener = new TcpListener(IPAddress.Parse(_host), _port);
                listener.Start();
            }
            catch (Exception ex)
            {
                return (false, $"failed to listen on {_host}:{_port}: {ex.Message}");
            }

            // WS listener (for the CF tunnel) — best effort: if its port is busy, TCP still works.
            HttpListener? wsListener = null;
            if (_wsPort > 0)
            {
                try
                {
                    wsListener = new HttpListener();
                    wsListener.Prefixes.Add($"http://127.0.0.1:{_wsPort}/");
                    wsListener.Prefixes.Add($"http://localhost:{_wsPort}/");
                    wsListener.Start();
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[remote] WS listener on 127.0.0.1:{_wsPort} failed: {ex.Message} (continuing TCP-only)");
                    wsListener = null;
                }
            }

            _listener = listener;
            _wsListener = wsListener;
            _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
            _defaultToken = _token ?? "";
            _cts = new CancellationTokenSource();

            if (saveToken)
            {
                var config = ModuleConfig.Load();
                config.Token = _token;
                config.Save();
            }

            AddEvent("activate", _token is null
                ? $"free entry on {_host}:{ActualPort}" + (_wsListener is not null ? $" + ws :{_wsPort}" : "")
                : $"token required on {_host}:{ActualPort}" + (_wsListener is not null ? $" + ws :{_wsPort}" : ""));
            AuditLog.LogGate($"server ACTIVATED: {(_token is null ? "free entry" : "token required")} on {_host}:{ActualPort}");
            Console.Error.WriteLine($"[remote] gate ACTIVATED on {_host}:{ActualPort} ({(_token is null ? "free entry" : "token required")})" +
                                    (_wsListener is not null ? $" + ws :{_wsPort}" : ""));

            var ct = _cts.Token;
            _ = Task.Run(() => AcceptLoopAsync(listener, ct));
            if (wsListener is not null)
                _ = Task.Run(() => WsAcceptLoopAsync(wsListener, ct));
            return (true, null);
        }
    }

    /// <summary>
    /// Stop the QCP server: close BOTH listeners and ALL active connections (the owner may rotate
    /// the key right after). The WebUI stays up.
    /// </summary>
    public (bool Ok, string? Error) Deactivate()
    {
        lock (_stateLock)
        {
            if (_listener is null)
                return (false, "server is not active");

            var listener = _listener;
            var wsListener = _wsListener;
            var cts = _cts;
            _listener = null;
            _wsListener = null;
            _cts = null;
            _token = null;

            try { cts?.Cancel(); } catch { /* best effort */ }
            try { listener.Stop(); } catch { /* best effort */ }
            try { wsListener?.Stop(); } catch { /* best effort */ }

            foreach (var info in _connections.Values)
            {
                try { info.Close(); } catch { /* best effort */ }
            }
            _connections.Clear();

            AddEvent("deactivate", "server stopped, active connections closed");
            AuditLog.LogGate("server DEACTIVATED");
            Console.Error.WriteLine("[remote] gate DEACTIVATED (connections closed)");
            return (true, null);
        }
    }

    // ── TCP accept loop ────────────────────────────────────────────────────────────────

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync();
            }
            catch
            {
                break; // listener stopped (deactivate) or disposed
            }

            var peer = client.Client.RemoteEndPoint?.ToString() ?? "?";
            var info = new ConnectionInfo(peer, "tcp", () => { try { client.Close(); } catch { /* best effort */ } });

            // Register UNDER the state lock (bughunt iter-2 M1): Deactivate clears
            // _connections and stops the listener — without this check a connection accepted
            // in the tiny window before the listener stopped could be added AFTER the clear and
            // survive deactivation (invisible in the WebUI, free entry). Same for the WS loop.
            lock (_stateLock)
            {
                if (_listener is null || ct.IsCancellationRequested)
                {
                    try { client.Close(); } catch { /* best effort */ }
                    continue; // gate went away between Accept and here
                }
                // Connection cap (bughunt iter-3 L9): each connection costs a task + handshake
                // state; unauthenticated ones hold resources for up to the 10 s auth timeout.
                // The harness holds 1–2, so this never bites legitimate use.
                if (_connections.Count >= Limits.MaxConnections)
                {
                    try { client.Close(); } catch { /* best effort */ }
                    AddEvent("rejected", $"{peer} (connection cap {Limits.MaxConnections})");
                    AuditLog.LogGate($"connection REJECTED (cap {Limits.MaxConnections} reached) from {peer}");
                    Console.Error.WriteLine($"[remote] connection from {peer} REJECTED (cap {Limits.MaxConnections})");
                    continue;
                }
                _connections[info.Id] = info;
            }
            AddEvent("connect", info.Peer);
            AuditLog.LogGate($"connection from {info.Peer}");
            Console.Error.WriteLine($"[remote] connection from {info.Peer} (tcp)");

            // Concurrent connections: each in its own task (the harness holds one forever,
            // test clients / a second agent may connect on another).
            _ = Task.Run(() => ServeConnectionAsync(client.GetStream(), info));
        }
    }

    // ── WS accept loop (R6b — the CF-tunnel path) ───────────────────────────────────────

    private async Task WsAcceptLoopAsync(HttpListener wsListener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await wsListener.GetContextAsync();
            }
            catch
            {
                break; // listener stopped (deactivate) or disposed
            }

            // Origin guard (bughunt iter-3 H3): browsers ALWAYS send Origin on WebSocket
            // handshakes and treat 127.0.0.1 as a trusted origin — without this check ANY
            // webpage the owner visits could open ws://127.0.0.1:<wsport> and, in free-entry
            // mode, get a full QCP channel (shell/desktop). Non-browser clients (harness,
            // cloudflared, CLI tools) send no Origin and pass through.
            var peerEarly = ctx.Request.RemoteEndPoint?.ToString() ?? "?";
            string? origin = ctx.Request.Headers["Origin"];
            if (!IsTrustedWsOrigin(origin, _wsPort))
            {
                AddEvent("rejected", $"{peerEarly} (ws, untrusted origin '{origin}')");
                AuditLog.LogGate($"WS connection REJECTED (untrusted origin '{origin}') from {peerEarly}");
                Console.Error.WriteLine($"[remote] WS connection from {peerEarly} REJECTED (untrusted origin '{origin}')");
                try { ctx.Response.StatusCode = 403; ctx.Response.Close(); } catch { /* best effort */ }
                continue;
            }

            WebSocket ws;
            try
            {
                var wsCtx = await ctx.AcceptWebSocketAsync(null);
                ws = wsCtx.WebSocket;
            }
            catch
            {
                // Not a WebSocket upgrade (or rejected) — answer 400 and move on.
                try { ctx.Response.StatusCode = 400; ctx.Response.Close(); } catch { /* best effort */ }
                continue;
            }

            var peer = ctx.Request.RemoteEndPoint?.ToString() ?? "?";
            var info = new ConnectionInfo(peer, "ws", () => { try { ws.Dispose(); } catch { /* best effort */ } });

            // Register UNDER the state lock — same deactivation race as the TCP loop (M1).
            lock (_stateLock)
            {
                if (_listener is null || ct.IsCancellationRequested)
                {
                    try { ws.Dispose(); } catch { /* best effort */ }
                    continue; // gate went away between Accept and here
                }
                // Connection cap (bughunt iter-3 L9) — same rationale as the TCP loop.
                if (_connections.Count >= Limits.MaxConnections)
                {
                    try { ws.Dispose(); } catch { /* best effort */ }
                    AddEvent("rejected", $"{peer} (ws, connection cap {Limits.MaxConnections})");
                    AuditLog.LogGate($"WS connection REJECTED (cap {Limits.MaxConnections} reached) from {peer}");
                    Console.Error.WriteLine($"[remote] WS connection from {peer} REJECTED (cap {Limits.MaxConnections})");
                    continue;
                }
                _connections[info.Id] = info;
            }
            AddEvent("connect", $"{info.Peer} (ws)");
            AuditLog.LogGate($"WS connection from {info.Peer}");
            Console.Error.WriteLine($"[remote] connection from {info.Peer} (ws)");

            var stream = new WsStream(ws);
            _ = Task.Run(() => ServeConnectionAsync(stream, info));
        }
    }

    // ── Shared connection serving (TCP and WS) ──────────────────────────────────────────

    private async Task ServeConnectionAsync(Stream stream, ConnectionInfo info)
    {
        try
        {
            var io = new QcpStreamIO(stream, stream);

            // The token required at CONNECT time (deactivate/reactivate later doesn't affect
            // already-established connections — deactivation closes them anyway).
            string? tokenAtConnect;
            lock (_stateLock) tokenAtConnect = _token;

            var module = new RemoteModule(io, tokenAtConnect, chat =>
            {
                if (!string.IsNullOrEmpty(chat)) info.Chat = chat;
            });

            // Handshake: token check (if required) + capabilities. False = auth failed
            // (an error frame was sent to the peer, or the peer went away).
            if (!await module.HandshakeAsync())
            {
                AddEvent("rejected", info.Peer);
                AuditLog.LogGate($"connection REJECTED during handshake: {info.Peer}");
                Console.Error.WriteLine($"[remote] connection rejected during handshake: {info.Peer}");
                return;
            }

            Console.Error.WriteLine($"[remote] handshake ok ({info.Peer}); entering read loop");
            while (await module.ProcessNextFrameAsync())
            {
                // loop until EOF
            }
        }
        catch (EndOfStreamException)
        {
            // peer went away — normal
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[remote] connection error ({info.Peer}): {ex.Message}");
        }
        finally
        {
            _connections.TryRemove(info.Id, out _);
            var seconds = (int)(DateTime.Now - info.ConnectedAt).TotalSeconds;
            AddEvent("disconnect", $"{info.Peer} (after {seconds}s)");
            Console.Error.WriteLine($"[remote] connection closed ({info.Peer})");
            try { info.Close(); } catch { /* best effort */ }
        }
    }

    // ── State for the WebUI ────────────────────────────────────────────────────────────

    /// <summary>
    /// Snapshot for GET /api/gate: server state, active connections, event log (newest first),
    /// and the default token for the WebUI prefill. The token is returned in clear text on
    /// purpose: the WebUI is the owner's local console (bound to 127.0.0.1, open by decision).
    /// </summary>
    public object GetState()
    {
        lock (_stateLock)
        {
            var connections = _connections.Values
                .OrderBy(c => c.ConnectedAt)
                .Select(c => new
                {
                    peer = c.Peer,
                    sinceSec = (int)(DateTime.Now - c.ConnectedAt).TotalSeconds,
                    chat = c.Chat,
                    transport = c.Transport,
                })
                .ToList();

            List<object> events;
            lock (_eventsLock)
            {
                events = _events.AsEnumerable().Reverse()
                    .Select(e => (object)new { time = e.Time.ToString("O"), kind = e.Kind, detail = e.Detail })
                    .ToList();
            }

            return new
            {
                listening = _listener is not null,
                autostart = AutoStart,
                port = _port,
                actualPort = ActualPort,
                wsPort = _wsPort,
                tokenSet = _token is not null,
                defaultToken = string.IsNullOrEmpty(_defaultToken) ? null : _defaultToken,
                connections,
                events,
            };
        }
    }

    // ── Event log ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Pure decision logic of the WS Origin guard (bughunt iter-3 H3): accept empty/missing
    /// Origin (non-browser clients — the harness, cloudflared, CLI tools — send none) and
    /// loopback origins addressing this machine's WS port. Everything else is refused: a
    /// browser page ALWAYS sends Origin, so this is what stops a drive-by webpage from
    /// driving the QCP channel (shell/desktop) through ws://127.0.0.1:&lt;wsport&gt; in
    /// free-entry mode. Loopback origins are accepted because only a page actually served
    /// from this machine could carry one (browsers set Origin from the page's real URL).
    /// </summary>
    internal static bool IsTrustedWsOrigin(string? origin, int wsPort)
    {
        if (string.IsNullOrEmpty(origin)) return true;
        string portSuffix = $":{wsPort}";
        return string.Equals(origin, $"http://127.0.0.1{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, $"http://localhost{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, $"http://[::1]{portSuffix}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, "http://127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, "http://localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(origin, "http://[::1]", StringComparison.OrdinalIgnoreCase);
    }

    private void AddEvent(string kind, string detail)
    {
        lock (_eventsLock)
        {
            _events.Add(new GateEvent(DateTime.Now, kind, detail));
            if (_events.Count > Limits.GateEventRingSize) _events.RemoveAt(0); // ring: keep the last N
        }
    }
}