using System.Globalization;

namespace Remote.Module;

/// <summary>
/// Entry point for the Remote QCP module (R6a security model, owner-approved).
///
/// The module's WebUI console is ALWAYS up (when --webui is set) — that is the owner's local
/// control panel. The QCP TCP server starts ONLY on the user's explicit command:
///   - by default (no flags): manual activation from the WebUI ("Управление" tab);
///   - --autostart on: the server starts at launch (dev convenience — no terminal fiddling).
///
/// Token: --token &lt;tok&gt; preselects the gate token (the WebUI field is prefilled with it);
/// the token can also be entered and saved from the WebUI (ModuleConfig, module-side storage —
/// never the browser). No token = free entry (every connection accepted and logged). The client
/// presents the token in an auth frame during the handshake (RemoteModule.HandshakeAsync,
/// qcp/docs/QCP.md §5.2).
///
/// The user watches who connects and when (WebUI connections panel + event log) and can
/// deactivate at any time (rotate the key, switch to free entry).
///
/// stdout/stderr carry ONLY diagnostics (the harness may pump stderr); the protocol lives on
/// the socket.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        // Numeric output is machine-readable: force invariant culture globally.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;

        // Args: --port <port> (default 8766), --host <host> (default 127.0.0.1 = localhost only),
        //       --webui <port> (0/absent = no WebUI), --wsport <port> (default 8768; 0 = no WS),
        //       --token <tok> (preselected gate token),
        //       --autostart [on|off] (default off: manual activation via the WebUI),
        //       --tunnel (enable the Cloudflare quick tunnel; requires --cloudflared),
        //       --cloudflared <path> (path to cloudflared.exe, for --tunnel).
        int port = 8766;
        string host = "127.0.0.1";
        int webuiPort = 0;
        int wsPort = 8768;
        string? tokenFlag = null;
        bool autostart = false;
        bool tunnel = false;
        string? cloudflaredPath = null;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p))
            {
                port = p;
                i++;
            }
            else if (args[i] == "--host" && i + 1 < args.Length)
            {
                host = args[i + 1];
                i++;
            }
            else if (args[i] == "--webui" && i + 1 < args.Length && int.TryParse(args[i + 1], out var w))
            {
                webuiPort = w;
                i++;
            }
            else if (args[i] == "--wsport" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ws))
            {
                wsPort = ws;
                i++;
            }
            else if (args[i] == "--token" && i + 1 < args.Length)
            {
                tokenFlag = args[i + 1];
                i++;
            }
            else if (args[i] == "--autostart")
            {
                autostart = true; // bare flag = on
                if (i + 1 < args.Length)
                {
                    var v = args[i + 1].ToLowerInvariant();
                    if (v is "on" or "true" or "1") autostart = true;
                    else if (v is "off" or "false" or "0") autostart = false;
                    else continue; // unknown value: ignore it, keep on
                    i++;
                }
            }
            else if (args[i] == "--tunnel")
            {
                tunnel = true;
            }
            else if (args[i] == "--cloudflared" && i + 1 < args.Length)
            {
                cloudflaredPath = args[i + 1];
                i++;
            }
        }

        Console.Error.WriteLine($"[remote] QCP module starting (pid={Environment.ProcessId})");

        // Saved token (WebUI "запомнить") is the prefill; the --token flag wins for this run.
        var config = ModuleConfig.Load();
        string? defaultToken = tokenFlag ?? (string.IsNullOrWhiteSpace(config.Token) ? null : config.Token);
        var gate = new GateService(host, port, wsPort, autostart, defaultToken);

        // Tunnel (R6b): --tunnel enables the Cloudflare quick tunnel — the module announces its
        // presence (the remote machine is the one behind NAT). --cloudflared points at the exe.
        // The tunnel targets the WS port and is independent of the gate (stable URL across
        // deactivate/activate); the WebUI can also start/stop it manually.
        TunnelService? tunnelService = null;
        if (tunnel)
        {
            if (string.IsNullOrWhiteSpace(cloudflaredPath))
            {
                Console.Error.WriteLine("[remote] ERROR: --tunnel requires --cloudflared <path to cloudflared.exe>. Exiting.");
                return 1;
            }
            // The tunnel forwards to the WS port — with --wsport 0 there is nothing to forward
            // to (bughunt iter-2 L10): fail fast with a clear message instead of cloudflared
            // targeting port 0 and dying obscurely.
            if (wsPort == 0)
            {
                Console.Error.WriteLine("[remote] ERROR: --tunnel requires a WS port (--wsport 0 disables the WS listener; the tunnel would have nothing to forward to). Exiting.");
                return 1;
            }
            tunnelService = new TunnelService(cloudflaredPath, wsPort);
            var (tok, terr) = tunnelService.Start();
            if (!tok) Console.Error.WriteLine($"[remote] tunnel start failed: {terr}");
        }

        // The WebUI console is ALWAYS up: it is where the owner activates the server and
        // watches connections (R6a decision — no flag gating the console itself).
        if (webuiPort > 0)
        {
            try
            {
                var webUi = new WebUiServer(webuiPort, gate, tunnelService);
                webUi.Start();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[remote] failed to start WebUI on port {webuiPort}: {ex.Message}");
                // Bughunt iter-3 M4: without the WebUI and without autostart there is NO way to
                // activate the server — don't zombie (a process that runs forever doing nothing,
                // looking "started" while being unusable). Exit instead (ProcessExit stops the
                // tunnel, so cloudflared is not orphaned).
                if (!autostart)
                {
                    Console.Error.WriteLine("[remote] ERROR: WebUI failed and autostart is off — the server could never be activated. Exiting.");
                    return 1;
                }
            }
        }
        else if (!autostart)
        {
            Console.Error.WriteLine("[remote] ERROR: no WebUI (--webui not set) and autostart off — the server could never be activated. Exiting.");
            return 1;
        }

        if (autostart)
        {
            var (ok, error) = gate.Activate(defaultToken, saveToken: false);
            if (!ok)
            {
                Console.Error.WriteLine($"[remote] autostart failed: {error}");
                return 1;
            }
            // gate.ActualPort — the REAL bound port (--port 0 → OS-assigned; M3).
            Console.Error.WriteLine($"[remote] TCP-LISTENING {gate.ActualPort} (host={host}, autostart, entry={(defaultToken is null ? "free" : "token")})");
        }
        else
        {
            Console.Error.WriteLine($"[remote] QCP server OFF — activate it manually in the WebUI (http://127.0.0.1:{webuiPort}/)");
        }

        // Keep the process alive: the accept loop runs inside the gate's task, the WebUI has its own.
        // Graceful shutdown (bug C9): on Ctrl+C stop the tunnel first — otherwise cloudflared is
        // left orphaned — and on any process exit do a best-effort cleanup.
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true; // suppress the default kill, clean up, then exit
            tunnelService?.Stop();
            Environment.Exit(0);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { tunnelService?.Stop(); } catch { /* best effort */ }
        };
        await Task.Delay(Timeout.InfiniteTimeSpan);
        return 0;
    }
}