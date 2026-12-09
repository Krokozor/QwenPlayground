using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Remote.Module;

/// <summary>
/// Cloudflare quick-tunnel manager (R6b). Spawns <c>cloudflared tunnel --url http://localhost:&lt;wsPort&gt;</c>
/// as a child process, scrapes the ephemeral public URL (<c>https://&lt;random&gt;.trycloudflare.com</c>)
/// from its stdout/stderr, and exposes it for the WebUI so the owner can hand it to the harness.
///
/// Why the WS port: Cloudflare quick tunnels speak HTTP/WebSocket (not raw TCP), so the tunnel
/// targets the module's WebSocket server (GateService's WS listener). The harness then connects
/// via <c>wss://&lt;random&gt;.trycloudflare.com</c> (same host, wss scheme) — QCP frames ride WebSocket
/// binary messages (WsStream). The R6a token still gates the QCP handshake inside the tunnel.
///
/// The tunnel is independent of the gate: its URL stays stable across gate deactivate/activate
/// (only a cloudflared restart changes it). Owner decision: "Remote announces its presence" —
/// the module (not the harness) brings the tunnel up, because the remote machine is the one
/// behind NAT announcing "here I am, connect to me".
///
/// Best-effort like AuditLog: a missing cloudflared.exe or a failed start must never crash the
/// module — it is reported via Status and the WebUI.
/// </summary>
public sealed class TunnelService
{
    private readonly string _cloudflaredPath;
    private readonly int _wsPort;
    private readonly object _lock = new();

    private Process? _proc;
    private string? _url;
    private string _status = "stopped"; // stopped | starting | running | exited | failed: <msg>

    private static readonly Regex UrlRegex = new(@"https://[\w-]+\.trycloudflare\.com", RegexOptions.Compiled);

    public TunnelService(string cloudflaredPath, int wsPort)
    {
        _cloudflaredPath = cloudflaredPath;
        _wsPort = wsPort;
    }

    /// <summary>Current public URL (null until cloudflared reports it).</summary>
    public string? Url { get { lock (_lock) return _url; } }

    /// <summary>Whether cloudflared is currently running.</summary>
    public bool IsRunning
    {
        get { lock (_lock) return _proc is { } p && !p.HasExited; }
    }

    /// <summary>Human-readable state for the WebUI.</summary>
    public string Status { get { lock (_lock) return _status; } }

    /// <summary>
    /// Spawn cloudflared and start scraping the URL. No-op if already running. The URL appears
    /// in <see cref="Url"/> within a few seconds (cloudflared prints it to stderr on startup).
    /// </summary>
    public (bool Ok, string? Error) Start()
    {
        lock (_lock)
        {
            if (_proc is { } existing && !existing.HasExited)
                return (false, "tunnel is already running");

            if (!File.Exists(_cloudflaredPath))
            {
                _status = $"failed: cloudflared not found at '{_cloudflaredPath}'";
                return (false, _status);
            }

            _url = null;
            _status = "starting";
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = _cloudflaredPath,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                psi.ArgumentList.Add("tunnel");
                psi.ArgumentList.Add("--url");
                psi.ArgumentList.Add($"http://localhost:{_wsPort}");
                psi.ArgumentList.Add("--no-autoupdate");

                var proc = Process.Start(psi);
                if (proc is null)
                {
                    _status = "failed: Process.Start returned null";
                    return (false, _status);
                }
                _proc = proc;

                // Drain BOTH streams (cloudflared may print the URL to either; stopping the drain
                // would fill the pipe buffer and block cloudflared). Capture the URL once.
                _ = Task.Run(() => DrainAsync(proc.StandardOutput, proc));
                _ = Task.Run(() => DrainAsync(proc.StandardError, proc));
                _ = Task.Run(async () =>
                {
                    try { await proc.WaitForExitAsync(); } catch { /* best effort */ }
                    lock (_lock)
                    {
                        if (ReferenceEquals(_proc, proc))
                        {
                            _status = "exited";
                            _url = null;
                        }
                    }
                });

                Console.Error.WriteLine($"[remote] tunnel: cloudflared started (pid={proc.Id}), targeting ws port {_wsPort}");
                return (true, null);
            }
            catch (Exception ex)
            {
                _status = $"failed: {ex.Message}";
                _proc = null;
                return (false, _status);
            }
        }
    }

    /// <summary>Kill cloudflared (the public URL dies with it).</summary>
    public void Stop()
    {
        lock (_lock)
        {
            var proc = _proc;
            _proc = null;
            _url = null;
            _status = "stopped";
            if (proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
                try { proc.Dispose(); } catch { /* best effort */ }
            }
            Console.Error.WriteLine("[remote] tunnel: stopped");
        }
    }

    private async Task DrainAsync(StreamReader reader, Process proc)
    {
        try
        {
            string? line;
            while ((line = await reader.ReadLineAsync()) is not null)
            {
                // Bughunt iter-3 L8: cloudflared is CHATTY (connection logs on every request);
                // echoing every line to stderr bloats the log the harness may pump. Keep the
                // diagnostics that matter: the URL (TryCaptureUrl logs it) and anything that
                // looks like an error/warning.
                if (line.Contains("err", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("wrn", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine($"[cloudflared] {line}");
                }
                TryCaptureUrl(line);
            }
        }
        catch
        {
            // Process killed / pipes closed — normal on Stop.
        }
    }

    private void TryCaptureUrl(string line)
    {
        lock (_lock)
        {
            if (_url is not null) return; // first URL wins
            var m = UrlRegex.Match(line);
            if (m.Success)
            {
                _url = m.Value;
                _status = "running";
                Console.Error.WriteLine($"[remote] TUNNEL URL: {m.Value}  (harness connects via wss://{m.Value["https://".Length..]})");
            }
        }
    }

    /// <summary>Snapshot for GET /api/tunnel (WebUI polling).</summary>
    public object GetState()
    {
        lock (_lock)
        {
            return new
            {
                running = _proc is { } p && !p.HasExited,
                url = _url,
                status = _status,
                wsPort = _wsPort,
                cloudflared = _cloudflaredPath,
            };
        }
    }
}
