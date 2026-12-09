using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Remote.Module.Protocol;

namespace Remote.Module;

/// <summary>
/// The Remote QCP module: runs on a remote machine and gives the agent control over it.
///
/// Stage R2: the <c>shell</c> tool plus file tools (read_file / write_file / list_dir / grep /
/// glob). Later phases add desktop control (screenshot/mouse/keyboard), interactive console
/// (ConPTY), and a WebUI for configuration.
///
/// Transport is TCP (the harness connects as a client via QcpServerConfig.Url); the protocol
/// layer (QcpStreamIO/QcpEnvelope) is identical to the stdio modules — QCP is transport-agnostic.
/// The module name on the wire is "remote" (no underscore — namespaced tools parse at the first
/// underscore).
/// </summary>
public sealed class RemoteModule
{
    private readonly QcpStreamIO _io;

    /// <summary>Token required from the client during the handshake (R6a); null = free entry.</summary>
    private readonly string? _requiredToken;

    /// <summary>Notified with the chat GUID from request envelopes (GateService tracks connections).</summary>
    private readonly Action<string>? _onChat;

    /// <summary>Monotonic counter for BIN frame ids (screenshot and future binary tools).</summary>
    private int _binCounter;

    public RemoteModule(QcpStreamIO io, string? requiredToken = null, Action<string>? onChat = null)
    {
        _io = io;
        _requiredToken = string.IsNullOrWhiteSpace(requiredToken) ? null : requiredToken;
        _onChat = onChat;
    }

    /// <summary>
    /// Handshake (R6a): if a token is required — wait for the client's auth frame
    /// (Limits.AuthTimeout, shared protocol constant — stays below the harness's capabilities
    /// timeout so the auth-error frame arrives in time), verify it, then send capabilities.
    /// Without a token — send capabilities immediately (no auth frame is expected; a token-less
    /// module simply never checks it).
    ///
    /// Capabilities flow ONLY module→harness, so the token travels in a separate auth frame from
    /// the client (type="auth", payload.token) — qcp/docs/QCP.md §5.2 «Аутентификация». On failure
    /// an error envelope is sent to the peer, so the harness fails the handshake fast instead of
    /// waiting out its 15s timeout. Returns false when auth failed or the peer went away.
    /// </summary>
    public async Task<bool> HandshakeAsync()
    {
        if (_requiredToken is not null)
        {
            var readTask = _io.ReadFrameAsync();
            var timeoutTask = Task.Delay(Limits.AuthTimeout);
            if (await Task.WhenAny(readTask, timeoutTask) != readTask)
            {
                await SendAuthErrorAsync($"auth timeout: no frame received in {Limits.AuthTimeout.TotalSeconds:F0}s");
                return false;
            }

            byte kind;
            byte[] payload;
            try
            {
                (kind, payload) = await readTask;
            }
            catch (EndOfStreamException)
            {
                return false; // peer closed without sending auth — nothing to answer to
            }

            if (kind != QcpStreamIO.KindJson)
            {
                await SendAuthErrorAsync("expected a JSON auth frame");
                return false;
            }

            QcpEnvelope env;
            try
            {
                env = QcpEnvelope.FromJson(Encoding.UTF8.GetString(payload));
            }
            catch
            {
                await SendAuthErrorAsync("malformed auth frame");
                return false;
            }

            if (env.Type != "auth")
            {
                await SendAuthErrorAsync($"expected type=auth, got '{env.Type}'");
                return false;
            }

            string? token = null;
            try
            {
                if (env.Payload.ValueKind == JsonValueKind.Object &&
                    env.Payload.TryGetProperty("token", out var t) &&
                    t.ValueKind == JsonValueKind.String)
                    token = t.GetString();
            }
            catch
            {
                // malformed payload — treat as a missing token
            }

            if (!TokensEqual(token, _requiredToken))
            {
                await SendAuthErrorAsync("invalid token");
                return false;
            }
        }

        await SendCapabilitiesAsync();
        return true;
    }

    /// <summary>
    /// Constant-time token comparison (bughunt iter-2 L8): string != leaks the length of the
    /// common prefix via timing. FixedTimeEquals is branchless over the bytes — over TCP the
    /// channel is practically unexploitable, but the fix is free.
    /// </summary>
    private static bool TokensEqual(string? a, string? b)
    {
        if (a is null || b is null) return false;
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));
    }

    /// <summary>Sends an error envelope to the peer (auth failure). Best-effort: the peer may be gone.</summary>
    private async Task SendAuthErrorAsync(string message)
    {
        var env = new QcpEnvelope
        {
            Id = "auth-error",
            Type = "error",
            Payload = JsonSerializer.SerializeToElement(new { code = -1, message }),
        };
        try
        {
            await _io.WriteJsonAsync(env);
        }
        catch
        {
            // peer may have closed the socket — best effort
        }
    }

    /// <summary>Sends the capabilities (first message on a new connection, before any request).</summary>
    public async Task SendCapabilitiesAsync()
    {
        var env = new QcpEnvelope
        {
            Id = "cap-1",
            Type = "capabilities",
            Payload = JsonSerializer.SerializeToElement(new
            {
                name = "remote",
                version = "0.1.0",
                tools = new object[]
                {
                    new
                    {
                        name = "shell",
                        description = "Run a command on the remote machine and return stdout/stderr/exit code. " +
                                      "Uses cmd.exe on Windows, /bin/sh on Unix. Output is capped at 10 MB per stream; " +
                                      "for file operations prefer the dedicated file tools (read_file/write_file/list_dir/" +
                                      "grep/glob/get_file/put_file).",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                command = new { type = "string", description = "The command line to run." },
                                cwd = new { type = "string", description = "Working directory (optional; must exist)." },
                                timeout = new { type = "number", description = "Timeout in seconds (default 120)." },
                            },
                            required = new[] { "command" },
                        },
                    },
                    new
                    {
                        name = "read_file",
                        description = "Read a text file on the remote machine and return its content. " +
                                      "Binary files are reported, not shown. Size-capped (max_bytes).",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                path = new { type = "string", description = "File path (relative to the module's working dir, or absolute)." },
                                max_bytes = new { type = "number", description = "Max bytes to read (default 1000000)." },
                            },
                            required = new[] { "path" },
                        },
                    },
                    new
                    {
                        name = "write_file",
                        description = "Write content to a file on the remote machine (create/overwrite or append). " +
                                      "Parent directories are created automatically.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                path = new { type = "string", description = "File path." },
                                content = new { type = "string", description = "Content to write." },
                                append = new { type = "boolean", description = "Append instead of overwrite (default false)." },
                            },
                            required = new[] { "path", "content" },
                        },
                    },
                    new
                    {
                        name = "list_dir",
                        description = "List a directory on the remote machine: subdirectories and files with sizes.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                path = new { type = "string", description = "Directory path (default: current dir)." },
                            },
                        },
                    },
                    new
                    {
                        name = "grep",
                        description = "Search files on the remote machine for a regex pattern. Returns 'path:line: content' " +
                                      "matches. Skips binary files. Optional glob filter on file names.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                pattern = new { type = "string", description = "Regex pattern to search for." },
                                path = new { type = "string", description = "File or directory to search in." },
                                glob = new { type = "string", description = "Optional glob filter on file names (e.g. '*.cs')." },
                                ignore_case = new { type = "boolean", description = "Case-insensitive match (default false)." },
                                max_results = new { type = "number", description = "Max matches to return (default 100)." },
                            },
                            required = new[] { "pattern", "path" },
                        },
                    },
                    new
                    {
                        name = "glob",
                        description = "Find files on the remote machine matching a glob pattern (*, **, ?). " +
                                      "Returns matching paths relative to the base directory.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                pattern = new { type = "string", description = "Glob pattern (e.g. '**/*.cs', 'src/**/*.py')." },
                                base_path = new { type = "string", description = "Base directory to search under (default: current dir)." },
                            },
                            required = new[] { "pattern" },
                        },
                    },
                    new
                    {
                        name = "get_file",
                        description = "Download a file from the remote machine to the agent's machine. The file is " +
                                      "transferred as a binary frame and saved into the session's artifacts folder; the " +
                                      "response text names the original file and its size. Size-capped (40 MB). For text " +
                                      "you only need to read, prefer read_file.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                path = new { type = "string", description = "File path on the remote machine (relative to the module's working dir, or absolute)." },
                            },
                            required = new[] { "path" },
                        },
                    },
                    new
                    {
                        name = "put_file",
                        description = "Upload a file to the remote machine. Content is passed as base64 (decoded and " +
                                      "written binary-safe; parent dirs created; append optional). Size-capped (40 MB). " +
                                      "For plain text, write_file also works.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                path = new { type = "string", description = "Destination file path on the remote machine." },
                                content_base64 = new { type = "string", description = "Base64-encoded file content." },
                                append = new { type = "boolean", description = "Append instead of overwrite (default false)." },
                            },
                            required = new[] { "path", "content_base64" },
                        },
                    },
                    // ── Desktop tools (R3) — Win32, Windows-only ──────────────────────────
                    new
                    {
                        name = "screenshot",
                        description = "Capture the remote machine's screen (the whole virtual desktop, all monitors) and " +
                                      "return it as a PNG image attached to the response. The pixel coordinates in the image " +
                                      "are the SAME coordinates move/click/type use — read a position off the screenshot and " +
                                      "feed it back directly.",
                        input = new { type = "object", properties = new { } },
                    },
                    new
                    {
                        name = "move",
                        description = "Move the mouse cursor to screen coordinates (x, y) on the remote machine.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                x = new { type = "number", description = "X coordinate (pixels)." },
                                y = new { type = "number", description = "Y coordinate (pixels)." },
                                screenshot = new { type = "boolean", description = "Attach a post-action screenshot (default true). Set false for a burst of moves where only the final frame matters." },
                            },
                            required = new[] { "x", "y" },
                        },
                    },
                    new
                    {
                        name = "click",
                        description = "Click at screen coordinates (x, y) on the remote machine. Moves the cursor first, then clicks.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                x = new { type = "number", description = "X coordinate (pixels)." },
                                y = new { type = "number", description = "Y coordinate (pixels)." },
                                button = new { type = "string", description = "\"left\" (default), \"right\", or \"middle\"." },
                                clicks = new { type = "number", description = "1 (default), 2 (double), or 3 (triple)." },
                                screenshot = new { type = "boolean", description = "Attach a post-action screenshot (default true)." },
                            },
                            required = new[] { "x", "y" },
                        },
                    },
                    new
                    {
                        name = "scroll",
                        description = "Scroll the mouse wheel at screen coordinates (x, y) on the remote machine.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                x = new { type = "number", description = "X coordinate (pixels)." },
                                y = new { type = "number", description = "Y coordinate (pixels)." },
                                delta = new { type = "number", description = "Scroll amount: positive = down, negative = up." },
                                screenshot = new { type = "boolean", description = "Attach a post-action screenshot (default true)." },
                            },
                            required = new[] { "x", "y", "delta" },
                        },
                    },
                    new
                    {
                        name = "drag",
                        description = "Drag with the mouse from (x1, y1) to (x2, y2) on the remote machine.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                x1 = new { type = "number", description = "Start X." },
                                y1 = new { type = "number", description = "Start Y." },
                                x2 = new { type = "number", description = "End X." },
                                y2 = new { type = "number", description = "End Y." },
                                button = new { type = "string", description = "\"left\" (default), \"right\", or \"middle\"." },
                                screenshot = new { type = "boolean", description = "Attach a post-action screenshot (default true)." },
                            },
                            required = new[] { "x1", "y1", "x2", "y2" },
                        },
                    },
                    new
                    {
                        name = "type",
                        description = "Type text on the remote machine using Unicode input (layout-independent). Types at the " +
                                      "current focus — use focus_window / click first to put the caret where you want.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                text = new { type = "string", description = "The text to type." },
                            },
                            required = new[] { "text" },
                        },
                    },
                    new
                    {
                        name = "key",
                        description = "Press a key or key combination on the remote machine. key: \"enter\", \"tab\", \"escape\", " +
                                      "\"backspace\", \"delete\", \"space\", \"arrowup\"/\"arrowdown\"/\"arrowleft\"/\"arrowright\", " +
                                      "\"home\", \"end\", \"pageup\"/\"pagedown\", \"f1\"–\"f12\", \"win\", or a single character. " +
                                      "modifiers: \"ctrl\", \"shift\", \"alt\", \"win\", or combos like \"ctrl+shift\".",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                key = new { type = "string", description = "The key to press." },
                                modifiers = new { type = "string", description = "Optional modifiers held during the keypress." },
                            },
                            required = new[] { "key" },
                        },
                    },
                    new
                    {
                        name = "list_windows",
                        description = "List visible top-level windows on the remote machine: title, class, bounds, and which is focused.",
                        input = new { type = "object", properties = new { } },
                    },
                    new
                    {
                        name = "focus_window",
                        description = "Bring a window to the foreground on the remote machine, matched by a (partial, case-insensitive) title.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                title = new { type = "string", description = "Window title substring to match." },
                            },
                            required = new[] { "title" },
                        },
                    },
                    new
                    {
                        name = "info_at_point",
                        description = "Report which window/control is at screen point (x, y) on the remote machine: title, class, bounds.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                x = new { type = "number", description = "X coordinate (pixels)." },
                                y = new { type = "number", description = "Y coordinate (pixels)." },
                            },
                            required = new[] { "x", "y" },
                        },
                    },
                    new
                    {
                        name = "cursor_pos",
                        description = "Get the current mouse cursor position on the remote machine.",
                        input = new { type = "object", properties = new { } },
                    },
                    new
                    {
                        name = "whoami",
                        description = "Identify the remote machine: hostname, OS, user, screen resolution, and the module's working " +
                                      "directory. Use this to confirm WHICH machine you are controlling before doing multi-step work.",
                        input = new { type = "object", properties = new { } },
                    },
                    // ── Console tools (R4) — Windows ConPTY ─────────────────────────────
                    new
                    {
                        name = "pty_start",
                        description = "Start a process on a pseudo-console (Windows ConPTY) on the remote machine: it has a REAL " +
                                      "terminal — console input (ReadConsole, 'Press any key to continue' prompts), stdin reading " +
                                      "and screen output all work. Use pty_send to type into it and pty_read to read new output. " +
                                      "For simple commands WITHOUT interaction use the shell tool instead.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                command = new { type = "string", description = "Command to run (cmd syntax; wrapped with chcp 65001 for UTF-8)." },
                                cwd = new { type = "string", description = "Working directory (optional; default: the module's working dir)." },
                            },
                            required = new[] { "command" },
                        },
                    },
                    new
                    {
                        name = "pty_send",
                        description = "Type into a PTY process's terminal on the remote machine (started by pty_start): text and/or " +
                                      "a special key. Keys: enter, tab, escape, backspace, ctrl_c, ctrl_d, up, down, left, right, " +
                                      "home, end, delete, insert, f1-f12. Newlines in text become Enter. After sending, read the " +
                                      "response with pty_read.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                pid = new { type = "number", description = "PID of the PTY process (from pty_start)." },
                                text = new { type = "string", description = "Text to type (UTF-8; newlines become Enter)." },
                                key = new { type = "string", description = "Special key to press after the text (see list above)." },
                                enter = new { type = "boolean", description = "Press Enter after the text (default: true when text is given; key-only sends do NOT add Enter)." },
                            },
                            required = new[] { "pid" },
                        },
                    },
                    new
                    {
                        name = "pty_read",
                        description = "Read NEW output from a PTY process on the remote machine (started by pty_start): returns " +
                                      "everything that appeared since the last pty_read for this PID (per-process cursor), so a " +
                                      "REPL dialog loop is self-delimiting: send → read → send → read. Returns '(no new output)' " +
                                      "when nothing is new. The full history is in the log file (read_file).",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                pid = new { type = "number", description = "PID of the PTY process (from pty_start)." },
                                max_bytes = new { type = "number", description = "Max bytes to return in one call (default 65536)." },
                            },
                            required = new[] { "pid" },
                        },
                    },
                    new
                    {
                        name = "pty_stop",
                        description = "Stop a PTY process on the remote machine (started by pty_start): kills the " +
                                      "process tree and closes the pseudo-console.",
                        input = new
                        {
                            type = "object",
                            properties = new
                            {
                                pid = new { type = "number", description = "PID of the PTY process (from pty_start)." },
                            },
                            required = new[] { "pid" },
                        },
                    },
                    new
                    {
                        name = "pty_list",
                        description = "List the PTY sessions running on the remote machine: pid, state (running/exited), age, " +
                                      "command and log path.",
                        input = new { type = "object", properties = new { } },
                    },
                },
                events = Array.Empty<object>(),
                shelf = new
                {
                    @short = "Remote machine control: shell, files, desktop, console.",
                    @long = "A QCP module that runs on a remote machine and gives the agent control over it: " +
                           "shell commands, file operations (read/write/list/grep/glob/get_file/put_file), " +
                           "desktop control (screenshot/mouse/keyboard/windows) and an interactive console (ConPTY). " +
                           "Access is owner-gated: the server runs only when the owner activates it (WebUI) and can " +
                           "require a token.",
                },
            }),
        };
        await _io.WriteJsonAsync(env);
    }

    /// <summary>
    /// Reads the next frame and dispatches it. Returns false on EOF (the harness went away) so
    /// the caller can close the connection. Non-JSON frames are ignored.
    ///
    /// NOTE: requests are handled strictly sequentially per connection — a long tool (e.g. a
    /// 120s shell) blocks later requests on the SAME connection until it finishes. The harness
    /// holds one connection per module, so parallel tool calls queue up; this is a deliberate
    /// simplicity trade-off (a single agent drives the remote at a time).
    /// </summary>
    public async Task<bool> ProcessNextFrameAsync()
    {
        var (kind, payload) = await _io.ReadFrameAsync();
        if (kind != QcpStreamIO.KindJson)
            return true; // ignore non-JSON frames
        var env = QcpEnvelope.FromJson(Encoding.UTF8.GetString(payload));
        if (env.Type == "request")
            await HandleRequestAsync(env);
        return true;
    }

    private async Task HandleRequestAsync(QcpEnvelope env)
    {
        string name = env.Name ?? "";
        if (!string.IsNullOrEmpty(env.Chat)) _onChat?.Invoke(env.Chat);
        // Truncate the logged payload: put_file can carry tens of MB of base64, and stderr is
        // pumped into the harness log (bug B3 — log bloat). AuditLog truncates too.
        Console.Error.WriteLine($"[remote] request: tool={name} payload={Truncate(env.Payload.GetRawText(), 500)}");
        AuditLog.LogRequest(name, env.Payload.GetRawText());
        try
        {
            switch (name)
            {
                case "shell":
                    await HandleShellAsync(env);
                    break;
                case "read_file":
                    await HandleReadFileAsync(env);
                    break;
                case "write_file":
                    await HandleWriteFileAsync(env);
                    break;
                case "list_dir":
                    await HandleListDirAsync(env);
                    break;
                case "grep":
                    await HandleGrepAsync(env);
                    break;
                case "glob":
                    await HandleGlobAsync(env);
                    break;
                case "get_file":
                    await HandleGetFileAsync(env);
                    break;
                case "put_file":
                    await HandlePutFileAsync(env);
                    break;
                // ── Desktop tools (R3) ────────────────────────────────────────────────
                case "screenshot":
                    await HandleScreenshotAsync(env);
                    break;
                case "move":
                    await HandleMoveAsync(env);
                    break;
                case "click":
                    await HandleClickAsync(env);
                    break;
                case "scroll":
                    await HandleScrollAsync(env);
                    break;
                case "drag":
                    await HandleDragAsync(env);
                    break;
                case "type":
                    await HandleTypeAsync(env);
                    break;
                case "key":
                    await HandleKeyAsync(env);
                    break;
                case "list_windows":
                    await HandleListWindowsAsync(env);
                    break;
                case "focus_window":
                    await HandleFocusWindowAsync(env);
                    break;
                case "info_at_point":
                    await HandleInfoAtPointAsync(env);
                    break;
                case "cursor_pos":
                    await HandleCursorPosAsync(env);
                    break;
                case "whoami":
                    await HandleWhoamiAsync(env);
                    break;
                // ── Console tools (R4) ─────────────────────────────────────────────────
                case "pty_start":
                    await HandlePtyStartAsync(env);
                    break;
                case "pty_send":
                    await HandlePtySendAsync(env);
                    break;
                case "pty_read":
                    await HandlePtyReadAsync(env);
                    break;
                case "pty_stop":
                    await HandlePtyStopAsync(env);
                    break;
                case "pty_list":
                    await HandlePtyListAsync(env);
                    break;
                default:
                    await SendResponseAsync(env.Id, name, $"Unknown tool: {name}");
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[remote] ERROR in {name}:\n{ex}");
            AuditLog.LogError(name, ex.Message);
            await SendResponseAsync(env.Id, name, "Error: " + ex.Message);
        }
    }

    /// <summary>
    /// Runs a command on the remote machine (cmd.exe on Windows, /bin/sh on Unix), captures
    /// stdout/stderr/exit code, and returns them as a formatted response.
    /// </summary>
    private async Task HandleShellAsync(QcpEnvelope env)
    {
        var payload = env.Payload;
        string command = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("command", out var c)
            ? c.GetString() ?? ""
            : "";
        string? cwd = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("cwd", out var w)
            ? w.GetString()
            : null;
        // Fractional timeouts are honored too (the schema says "number"; 30.5 used to fall
        // through TryGetInt32 and silently become the 120 s default — bughunt iter-3 L6).
        int timeoutSec = payload.ValueKind == JsonValueKind.Object &&
                         payload.TryGetProperty("timeout", out var t) &&
                         t.ValueKind == JsonValueKind.Number && t.TryGetDouble(out var d) && d > 0
            ? (int)Math.Min(d, Limits.ShellMaxTimeoutSec)
            : Limits.ShellDefaultTimeoutSec;

        if (string.IsNullOrWhiteSpace(command))
        {
            await SendResponseAsync(env.Id, "shell", "Error: empty command.");
            return;
        }

        var psi = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        if (!string.IsNullOrEmpty(cwd))
        {
            // A missing cwd is an ERROR, not a silent fallback to the module's CWD (bughunt
            // iter-2 M2): the agent would run the command — and write files — in the wrong
            // directory without noticing.
            if (!Directory.Exists(cwd))
            {
                await SendResponseAsync(env.Id, "shell", $"Error: cwd not found: {cwd}");
                return;
            }
            psi.WorkingDirectory = cwd;
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        // Capped, snapshot-able readers (bug B4 + bughunt iter-3 H1): a command spewing
        // gigabytes must not OOM the remote machine (cap + drain), and a background grandchild
        // that inherits the output pipe must not block the request forever (bounded drain +
        // partial-output snapshot).
        var stdoutCap = new ProcessOutputReader.CappedCapture(Limits.ShellMaxOutputBytes);
        var stderrCap = new ProcessOutputReader.CappedCapture(Limits.ShellMaxOutputBytes);
        var stdoutTask = Task.Run(() => stdoutCap.RunAsync(proc.StandardOutput));
        var stderrTask = Task.Run(() => stderrCap.RunAsync(proc.StandardError));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try
        {
            await proc.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
            // Drain the reader tasks instead of abandoning them (bughunt iter-2 L1): after the
            // kill the pipes close, the tasks finish, and we can include whatever the command
            // printed before the kill. Bounded wait so a failed kill can never hang the request.
            var (capOut, capErr, _) = await DrainReadersAsync(
                stdoutTask, stderrTask, stdoutCap, stderrCap,
                TimeSpan.FromSeconds(Limits.ShellDrainTimeoutSec));

            var msg = new StringBuilder($"Error: command timed out after {timeoutSec}s.");
            if (!string.IsNullOrEmpty(capOut.Text))
            {
                msg.AppendLine();
                msg.AppendLine("--- stdout (partial) ---");
                msg.Append(capOut.Text.TrimEnd());
            }
            if (!string.IsNullOrEmpty(capErr.Text))
            {
                msg.AppendLine();
                msg.AppendLine("--- stderr (partial) ---");
                msg.Append(capErr.Text.TrimEnd());
            }
            await SendResponseAsync(env.Id, "shell", msg.ToString());
            return;
        }

        // Normal exit — but the readers may still be running: a background grandchild may hold
        // the output pipe open, so EOF never arrives (bughunt iter-3 H1, reproduced: the parent
        // exited in 48 ms while the readers stayed blocked 20 s+). Wait a bounded deadline, then
        // answer with whatever was captured instead of blocking the request queue forever.
        var (stdout, stderr, drainTimedOut) = await DrainReadersAsync(
            stdoutTask, stderrTask, stdoutCap, stderrCap,
            TimeSpan.FromSeconds(Limits.ShellDrainTimeoutSec));
        int code = proc.ExitCode;

        var sb = new StringBuilder();
        sb.Append("exit_code=").Append(code);
        if (!string.IsNullOrEmpty(stdout.Text))
        {
            sb.AppendLine();
            sb.AppendLine("--- stdout ---");
            sb.Append(stdout.Text.TrimEnd());
            if (stdout.Truncated) sb.AppendLine($"\n[stdout truncated at {Limits.ShellMaxOutputBytes} bytes]");
        }
        if (!string.IsNullOrEmpty(stderr.Text))
        {
            sb.AppendLine();
            sb.AppendLine("--- stderr ---");
            sb.Append(stderr.Text.TrimEnd());
            if (stderr.Truncated) sb.AppendLine($"\n[stderr truncated at {Limits.ShellMaxOutputBytes} bytes]");
        }
        if (drainTimedOut)
        {
            sb.AppendLine();
            sb.AppendLine($"note: output drain timed out after {Limits.ShellDrainTimeoutSec}s — the process exited, " +
                          "but a background child process may still hold the output pipe open. " +
                          "The output above is what was captured before the deadline.");
        }

        await SendResponseAsync(env.Id, "shell", sb.ToString());
    }

    /// <summary>
    /// Waits for the shell output readers with a deadline. On deadline (or a faulted reader)
    /// returns a SNAPSHOT of the partial output — bughunt iter-3 H1: after the process exits
    /// normally, a background grandchild may keep the pipe open, EOF never arrives, and waiting
    /// forever would block the connection's request queue permanently.
    /// </summary>
    private static async Task<(ProcessOutputReader.Captured Stdout, ProcessOutputReader.Captured Stderr, bool TimedOut)>
        DrainReadersAsync(
            Task<ProcessOutputReader.Captured> stdoutTask,
            Task<ProcessOutputReader.Captured> stderrTask,
            ProcessOutputReader.CappedCapture stdoutCap,
            ProcessOutputReader.CappedCapture stderrCap,
            TimeSpan deadline)
    {
        var drain = Task.WhenAll(stdoutTask, stderrTask);
        var winner = await Task.WhenAny(drain, Task.Delay(deadline));
        if (winner == drain)
        {
            try
            {
                return (await stdoutTask, await stderrTask, false);
            }
            catch
            {
                // Readers faulted on the closed streams — best-effort snapshot.
                return (stdoutCap.Snapshot(), stderrCap.Snapshot(), true);
            }
        }
        // Deadline hit: observe the drain task's exception (it may fault later when the streams
        // close) so it never becomes an unobserved-task exception.
        _ = drain.ContinueWith(
            t => { _ = t.Exception; },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return (stdoutCap.Snapshot(), stderrCap.Snapshot(), true);
    }

    private async Task SendResponseAsync(string reqId, string name, string text, string[]? binaryRefs = null)
    {
        var env = QcpEnvelope.Response(reqId, name, text, binaryRefs);
        // Safety net (bughunt iter-3 M1 family): a response whose JSON frame would exceed the
        // SHARED frame cap is rejected by the harness ("Frame too large" → read-loop break →
        // connection dead). Caller-controlled size params (read_file max_bytes, grep
        // max_results, pty_read max_bytes) and pathological JSON escaping could push a
        // response over the cap — refuse gracefully instead of killing the connection.
        if (!await _io.TryWriteJsonAsync(env, Qcp.Shared.QcpProtocolLimits.MaxFramePayloadBytes))
        {
            var tooLarge = QcpEnvelope.Response(reqId, name,
                $"Error: response too large for one QCP frame (> {Qcp.Shared.QcpProtocolLimits.MaxFramePayloadBytes / (1024 * 1024)} MB). " +
                "Narrow the request (smaller max_bytes/max_results, or use get_file/put_file for large files).");
            await _io.WriteJsonAsync(tooLarge);
        }
    }

    // ── File tools (R2) — delegate to FileOps, format the response ───────────────────

    private async Task HandleReadFileAsync(QcpEnvelope env)
    {
        string path = GetStr(env.Payload, "path") ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            await SendResponseAsync(env.Id, "read_file", "Error: empty path.");
            return;
        }
        int maxBytes = GetInt(env.Payload, "max_bytes", FileOps.DefaultReadMaxBytes);
        // (The max_bytes cap is enforced inside FileOps.ReadFile — single source of truth.)
        await SendResponseAsync(env.Id, "read_file", FileOps.ReadFile(path, maxBytes));
    }

    private async Task HandleWriteFileAsync(QcpEnvelope env)
    {
        string path = GetStr(env.Payload, "path") ?? "";
        string content = GetStr(env.Payload, "content") ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            await SendResponseAsync(env.Id, "write_file", "Error: empty path.");
            return;
        }
        bool append = GetBool(env.Payload, "append", false);
        await SendResponseAsync(env.Id, "write_file", FileOps.WriteFile(path, content, append));
    }

    private async Task HandleListDirAsync(QcpEnvelope env)
    {
        string path = GetStr(env.Payload, "path") ?? ".";
        await SendResponseAsync(env.Id, "list_dir", FileOps.ListDir(path));
    }

    private async Task HandleGrepAsync(QcpEnvelope env)
    {
        string pattern = GetStr(env.Payload, "pattern") ?? "";
        string path = GetStr(env.Payload, "path") ?? ".";
        if (string.IsNullOrWhiteSpace(pattern))
        {
            await SendResponseAsync(env.Id, "grep", "Error: empty pattern.");
            return;
        }
        string? glob = GetStr(env.Payload, "glob");
        bool ignoreCase = GetBool(env.Payload, "ignore_case", false);
        int maxResults = GetInt(env.Payload, "max_results", FileOps.DefaultGrepMaxResults);
        // (The max_results cap and the total time budget are enforced inside FileOps.Grep —
        // single source of truth.)
        await SendResponseAsync(env.Id, "grep", FileOps.Grep(pattern, path, glob, ignoreCase, maxResults));
    }

    private async Task HandleGlobAsync(QcpEnvelope env)
    {
        string pattern = GetStr(env.Payload, "pattern") ?? "";
        if (string.IsNullOrWhiteSpace(pattern))
        {
            await SendResponseAsync(env.Id, "glob", "Error: empty pattern.");
            return;
        }
        string? basePath = GetStr(env.Payload, "base_path");
        await SendResponseAsync(env.Id, "glob", FileOps.Glob(pattern, basePath));
    }

    // ── File transfer (R7): get_file (download via BIN frame) / put_file (upload via base64) ──

    /// <summary>Upper bound for a single transferred file (Limits.MaxTransferBytes). Must stay
    /// below the SHARED frame cap (QcpProtocolLimits.MaxFramePayloadBytes, 64 MB) with room for
    /// BIN-frame overhead and — for put_file — the base64 inflation inside the JSON envelope.
    /// Enforced by LimitsTests.</summary>
    private const long MaxTransferBytes = Limits.MaxTransferBytes;

    private async Task HandleGetFileAsync(QcpEnvelope env)
    {
        string path = GetStr(env.Payload, "path") ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            await SendResponseAsync(env.Id, "get_file", "Error: empty path.");
            return;
        }
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { await SendResponseAsync(env.Id, "get_file", $"Error: invalid path: {ex.Message}"); return; }

        if (!File.Exists(full))
        {
            await SendResponseAsync(env.Id, "get_file", $"Error: file not found: {full}");
            return;
        }
        var info = new FileInfo(full);
        if (info.Length > MaxTransferBytes)
        {
            await SendResponseAsync(env.Id, "get_file",
                $"Error: file too large ({info.Length} bytes > {MaxTransferBytes} limit). Chunked transfer is not implemented yet.");
            return;
        }

        byte[] data = await File.ReadAllBytesAsync(full);
        // TOCTOU guard (bughunt iter-3 L1): the file may have GROWN between the size check and
        // this read (a live log, a download in progress) — re-check so an oversized frame never
        // reaches the wire (the harness would kill the connection).
        if (data.Length > MaxTransferBytes)
        {
            await SendResponseAsync(env.Id, "get_file",
                $"Error: file grew past the transfer cap during read ({data.Length} bytes > {MaxTransferBytes} limit). " +
                "Try again when it stops changing.");
            return;
        }
        string fileName = Path.GetFileName(full);
        byte mime = MimeTagForExtension(Path.GetExtension(full));
        string binId = "bin-" + (++_binCounter);
        // BIN frame FIRST, response second (bughunt iter-2 L12): the harness buffers early
        // BIN frames by id (QcpClient._binaryBuffer) and binds them when the response lands,
        // so the order is safe — and if the peer dies between the two writes, the response
        // never claims a transfer that didn't make it onto the wire.
        await _io.WriteBinAsync(mime, binId, data);
        await SendResponseAsync(env.Id, "get_file",
            $"Transferred '{fileName}' ({data.Length} bytes) from the remote machine. The harness saved the " +
            $"binary frame into the session artifacts (path in the attachment).",
            new[] { binId });
    }

    private async Task HandlePutFileAsync(QcpEnvelope env)
    {
        string path = GetStr(env.Payload, "path") ?? "";
        string contentB64 = GetStr(env.Payload, "content_base64") ?? "";
        if (string.IsNullOrWhiteSpace(path))
        {
            await SendResponseAsync(env.Id, "put_file", "Error: empty path.");
            return;
        }
        if (string.IsNullOrWhiteSpace(contentB64))
        {
            await SendResponseAsync(env.Id, "put_file", "Error: empty content_base64.");
            return;
        }
        byte[] data;
        try { data = Convert.FromBase64String(contentB64); }
        catch (FormatException) { await SendResponseAsync(env.Id, "put_file", "Error: content_base64 is not valid base64."); return; }

        if (data.Length > MaxTransferBytes)
        {
            await SendResponseAsync(env.Id, "put_file",
                $"Error: decoded content too large ({data.Length} bytes > {MaxTransferBytes} limit).");
            return;
        }

        bool append = GetBool(env.Payload, "append", false);
        await SendResponseAsync(env.Id, "put_file", FileOps.WriteFileBytes(path, data, append));
    }

    /// <summary>MIME tag for a file extension (QCP.md §4.1): png→1 (the harness renders it as an image),
    /// txt→5, anything else→0 (saved as .bin). The protocol's mime set is small by design — the tags
    /// are shared constants (QcpProtocolLimits).</summary>
    private static byte MimeTagForExtension(string ext) => ext.ToLowerInvariant() switch
    {
        ".png" => Qcp.Shared.QcpProtocolLimits.MimePng,
        ".txt" => Qcp.Shared.QcpProtocolLimits.MimeTxt,
        _ => Qcp.Shared.QcpProtocolLimits.MimeUnknown,
    };

    // ── Desktop tools (R3) — delegate to DesktopControl, gate on Windows ──────────────

    /// <summary>
    /// Runs a desktop action that requires Windows, offloading the synchronous Win32 call to the
    /// thread pool. If the OS is not Windows, sends the not-supported message instead and returns false.
    /// </summary>
    private async Task<bool> RunDesktopAsync(QcpEnvelope env, string toolName, Func<Task> action)
    {
        if (!DesktopControl.IsSupported)
        {
            await SendResponseAsync(env.Id, toolName, DesktopControl.NotSupportedMessage);
            return false;
        }
        await action();
        return true;
    }

    /// <summary>
    /// Sends a desktop-tool response, optionally attaching a POST-action screenshot as a BIN frame
    /// (owner feature: visual feedback for coordinate tools — the agent sees where the cursor landed
    /// and what the click/drag hit, instead of guessing from coordinates alone). The screenshot is
    /// best-effort: if capture fails or the PNG exceeds the frame cap, the response degrades to
    /// text-only and the connection lives. Opt out per-call with screenshot=false (e.g. a burst of
    /// moves where only the final frame matters).
    /// </summary>
    private async Task SendDesktopResponseAsync(QcpEnvelope env, string toolName, string text, bool withScreenshot)
    {
        if (!withScreenshot || !DesktopControl.IsSupported)
        {
            await SendResponseAsync(env.Id, toolName, text);
            return;
        }
        byte[]? png = null;
        try { png = await Task.Run(DesktopControl.ScreenshotPng); }
        catch { /* best effort — a failed capture must not fail the action */ }
        int maxPng = Qcp.Shared.QcpProtocolLimits.MaxFramePayloadBytes - 64; // BIN overhead headroom
        if (png is null || png.Length == 0 || png.Length > maxPng)
        {
            await SendResponseAsync(env.Id, toolName, text);
            return;
        }
        string binId = "bin-" + (++_binCounter);
        // BIN frame FIRST, response second (L12 — the harness buffers early BIN frames by id).
        await _io.WriteBinAsync(Qcp.Shared.QcpProtocolLimits.MimePng, binId, png);
        await SendResponseAsync(env.Id, toolName,
            $"{text} [screenshot attached: {png.Length} bytes PNG]", new[] { binId });
    }

    private async Task HandleScreenshotAsync(QcpEnvelope env)
    {
        if (!await RunDesktopAsync(env, "screenshot", () => Task.CompletedTask)) return;
        var shot = await Task.Run(() =>
        {
            var (sx, sy, sw, sh) = DesktopControl.GetVirtualScreenBounds();
            return (Png: DesktopControl.ScreenshotPng(), X: sx, Y: sy, W: sw, H: sh);
        });
        // Graceful refusal (bughunt iter-2 H1): the SHARED frame cap is 64 MB on both sides —
        // a PNG above it (huge multi-monitor setups) would be rejected by the harness as a
        // protocol error, killing the connection. Answer with text instead: the connection lives.
        int maxPng = Qcp.Shared.QcpProtocolLimits.MaxFramePayloadBytes - 64; // BIN overhead headroom
        if (shot.Png.Length > maxPng)
        {
            await SendResponseAsync(env.Id, "screenshot",
                $"Error: screenshot too large ({shot.Png.Length} bytes > {maxPng} frame cap for {shot.W}x{shot.H}). " +
                "The PNG exceeds the QCP frame limit — capture a smaller region or reduce the display resolution.");
            return;
        }
        string binId = "bin-" + (++_binCounter);
        // BIN frame FIRST, response second (L12 — same rationale as get_file: the harness
        // buffers early BIN frames by id; an honest order on the wire).
        await _io.WriteBinAsync(Qcp.Shared.QcpProtocolLimits.MimePng, binId, shot.Png);
        await SendResponseAsync(env.Id, "screenshot",
            $"Screenshot of the remote virtual desktop: {shot.W}x{shot.H} at origin ({shot.X},{shot.Y}), {shot.Png.Length} bytes (PNG). " +
            $"Image pixel coordinates == move/click coordinates.", new[] { binId });
    }

    private async Task HandleMoveAsync(QcpEnvelope env)
    {
        int x = GetInt(env.Payload, "x", 0);
        int y = GetInt(env.Payload, "y", 0);
        bool screenshot = GetBool(env.Payload, "screenshot", true);
        if (!await RunDesktopAsync(env, "move", () => Task.CompletedTask)) return;
        await Task.Run(() => DesktopControl.MoveCursor(x, y));
        await SendDesktopResponseAsync(env, "move", $"Moved cursor to ({x}, {y}).", screenshot);
    }

    private async Task HandleClickAsync(QcpEnvelope env)
    {
        int x = GetInt(env.Payload, "x", 0);
        int y = GetInt(env.Payload, "y", 0);
        string button = GetStr(env.Payload, "button") ?? "left";
        int clicks = GetInt(env.Payload, "clicks", 1);
        bool screenshot = GetBool(env.Payload, "screenshot", true);
        if (!await RunDesktopAsync(env, "click", () => Task.CompletedTask)) return;
        await Task.Run(() => DesktopControl.Click(x, y, button, clicks));
        await SendDesktopResponseAsync(env, "click", $"{button} click ×{clicks} at ({x}, {y}).", screenshot);
    }

    private async Task HandleScrollAsync(QcpEnvelope env)
    {
        int x = GetInt(env.Payload, "x", 0);
        int y = GetInt(env.Payload, "y", 0);
        int delta = GetInt(env.Payload, "delta", 0);
        bool screenshot = GetBool(env.Payload, "screenshot", true);
        if (!await RunDesktopAsync(env, "scroll", () => Task.CompletedTask)) return;
        await Task.Run(() => DesktopControl.Scroll(x, y, delta));
        await SendDesktopResponseAsync(env, "scroll", $"Scrolled {delta} at ({x}, {y}).", screenshot);
    }

    private async Task HandleDragAsync(QcpEnvelope env)
    {
        int x1 = GetInt(env.Payload, "x1", 0);
        int y1 = GetInt(env.Payload, "y1", 0);
        int x2 = GetInt(env.Payload, "x2", 0);
        int y2 = GetInt(env.Payload, "y2", 0);
        string button = GetStr(env.Payload, "button") ?? "left";
        bool screenshot = GetBool(env.Payload, "screenshot", true);
        if (!await RunDesktopAsync(env, "drag", () => Task.CompletedTask)) return;
        await Task.Run(() => DesktopControl.Drag(x1, y1, x2, y2, button));
        await SendDesktopResponseAsync(env, "drag", $"Dragged {button} from ({x1}, {y1}) to ({x2}, {y2}).", screenshot);
    }

    private async Task HandleTypeAsync(QcpEnvelope env)
    {
        string text = GetStr(env.Payload, "text") ?? "";
        if (!await RunDesktopAsync(env, "type", () => Task.CompletedTask)) return;
        bool ok = await Task.Run(() => DesktopControl.TypeText(text));
        if (!ok && text.Length > 0)
        {
            await SendResponseAsync(env.Id, "type", "Error: SendInput inserted nothing (input blocked or UIPI).");
            return;
        }
        await SendResponseAsync(env.Id, "type",
            $"Typed {text.EnumerateRunes().Count()} chars: \"{Truncate(text, 60)}\"");
    }

    private async Task HandleKeyAsync(QcpEnvelope env)
    {
        string key = GetStr(env.Payload, "key") ?? "";
        string modifiers = GetStr(env.Payload, "modifiers") ?? "";
        if (string.IsNullOrWhiteSpace(key))
        {
            await SendResponseAsync(env.Id, "key", "Error: empty key.");
            return;
        }
        if (!await RunDesktopAsync(env, "key", () => Task.CompletedTask)) return;
        string? error = await Task.Run(() => DesktopControl.PressKey(key, modifiers));
        if (error is not null)
        {
            await SendResponseAsync(env.Id, "key", error);
            return;
        }
        var label = string.IsNullOrEmpty(modifiers) ? key : $"{modifiers}+{key}";
        await SendResponseAsync(env.Id, "key", $"Pressed {label}.");
    }

    private async Task HandleListWindowsAsync(QcpEnvelope env)
    {
        if (!await RunDesktopAsync(env, "list_windows", () => Task.CompletedTask)) return;
        string result = await Task.Run(DesktopControl.ListWindows);
        await SendResponseAsync(env.Id, "list_windows", result);
    }

    private async Task HandleFocusWindowAsync(QcpEnvelope env)
    {
        string title = GetStr(env.Payload, "title") ?? "";
        if (string.IsNullOrWhiteSpace(title))
        {
            await SendResponseAsync(env.Id, "focus_window", "Error: empty title.");
            return;
        }
        if (!await RunDesktopAsync(env, "focus_window", () => Task.CompletedTask)) return;
        string result = await Task.Run(() => DesktopControl.FocusWindow(title));
        await SendResponseAsync(env.Id, "focus_window", result);
    }

    private async Task HandleInfoAtPointAsync(QcpEnvelope env)
    {
        int x = GetInt(env.Payload, "x", 0);
        int y = GetInt(env.Payload, "y", 0);
        if (!await RunDesktopAsync(env, "info_at_point", () => Task.CompletedTask)) return;
        string result = await Task.Run(() => DesktopControl.GetInfoAtPoint(x, y));
        await SendResponseAsync(env.Id, "info_at_point", result);
    }

    private async Task HandleCursorPosAsync(QcpEnvelope env)
    {
        if (!await RunDesktopAsync(env, "cursor_pos", () => Task.CompletedTask)) return;
        var (x, y) = await Task.Run(DesktopControl.GetCursorPosition);
        await SendResponseAsync(env.Id, "cursor_pos", $"Cursor at ({x}, {y}).");
    }

    /// <summary>
    /// Identify the remote machine (cross-platform — works on non-Windows too, minus the screen).
    /// The agent's anchor for "which machine am I controlling".
    /// </summary>
    private async Task HandleWhoamiAsync(QcpEnvelope env)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"host:     {Environment.MachineName}");
        sb.AppendLine($"os:       {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"runtime:  {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"user:     {Environment.UserName}");
        sb.AppendLine($"cwd:      {Environment.CurrentDirectory}");
        sb.AppendLine($"pid:      {Environment.ProcessId}");
        if (DesktopControl.IsSupported)
        {
            var (x, y, w, h) = DesktopControl.GetVirtualScreenBounds();
            sb.AppendLine($"screen:   {w}x{h} (virtual desktop, origin {x},{y})");
        }
        else
        {
            sb.AppendLine("screen:   n/a (non-Windows — desktop tools unavailable)");
        }
        await SendResponseAsync(env.Id, "whoami", sb.ToString().TrimEnd());
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    // ── Console tools (R4) — delegate to PtySessions, gate on Windows (ConPTY) ─────────

    private const string ConPTYNotSupported =
        "ConPTY (interactive console) is only available on Windows (the remote module is running on a non-Windows OS).";

    private async Task HandlePtyStartAsync(QcpEnvelope env)
    {
        if (!OperatingSystem.IsWindows())
        {
            await SendResponseAsync(env.Id, "pty_start", ConPTYNotSupported);
            return;
        }
        string command = GetStr(env.Payload, "command") ?? "";
        if (string.IsNullOrWhiteSpace(command))
        {
            await SendResponseAsync(env.Id, "pty_start", "Error: 'command' is required.");
            return;
        }
        string? cwd = GetStr(env.Payload, "cwd");
        // Wrap in cmd.exe with the UTF-8 code page (chcp 65001), like the harness console shelf,
        // so input/output decode as UTF-8 and Cyrillic does not rot in the OEM code page.
        string commandLine = $"cmd /c chcp 65001 >nul & {command}";

        try
        {
            var (pid, logPath) = await Task.Run(() => PtySessions.Start(commandLine, cwd));

            // Detect an immediate crash (typo in the command): short poll, like shell detach.
            bool exited = false;
            var deadline = Environment.TickCount64 + Limits.PtyCrashDetectMs;
            while (Environment.TickCount64 < deadline)
            {
                try
                {
                    if (System.Diagnostics.Process.GetProcessById(pid).HasExited) { exited = true; break; }
                }
                catch (ArgumentException) { exited = true; break; }
                await Task.Delay(100);
            }

            if (exited)
            {
                string tail = await ReadLogTailAsync(logPath, 10);
                await SendResponseAsync(env.Id, "pty_start", $"pty: process exited immediately. Log: {logPath}{tail}");
                return;
            }

            await SendResponseAsync(env.Id, "pty_start",
                $"pty: running (pid {pid}). Log: {logPath}. Type into it with pty_send (text/keys), " +
                $"read new output with pty_read. Stop it with pty_stop.");
        }
        catch (Exception ex)
        {
            await SendResponseAsync(env.Id, "pty_start", "Error: " + ex.Message);
        }
    }

    /// <summary>
    /// Reads the last <paramref name="maxLines"/> lines of a PTY log for the pty_start crash-detection
    /// tail. The session's log writer still holds the file open (FileAccess.Write, FileShare.Read) when
    /// pty_start inspects it, so a plain <c>File.ReadAllLines</c> — which opens with FileShare.Read —
    /// hits a sharing violation: Windows checks sharing in BOTH directions, and the reader's share mode
    /// must also permit the writer's existing Write access (bughunt iter-4, BUG 2 — reproduced 2/2).
    /// Opening with FileShare.ReadWrite avoids the conflict. Bounded read (last 64 KB) so a huge log
    /// can't blow memory; best-effort — any failure yields an empty tail rather than failing the call.
    /// </summary>
    private static async Task<string> ReadLogTailAsync(string logPath, int maxLines)
    {
        if (!File.Exists(logPath)) return "";
        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int tailBytes = 64 * 1024;
            bool seeked = fs.Length > tailBytes;
            if (seeked) fs.Seek(-tailBytes, SeekOrigin.End);
            using var reader = new StreamReader(fs);
            var text = await reader.ReadToEndAsync();
            var lines = text.Split('\n');
            if (seeked && lines.Length > 1) lines = lines[1..]; // first line may be partial after a mid-file seek
            return "\n--- log tail ---\n" + string.Join("\n", lines.Take(maxLines));
        }
        catch
        {
            return "";
        }
    }

    private async Task HandlePtySendAsync(QcpEnvelope env)
    {
        if (!OperatingSystem.IsWindows())
        {
            await SendResponseAsync(env.Id, "pty_send", ConPTYNotSupported);
            return;
        }
        int pid = GetInt(env.Payload, "pid", 0);
        string text = GetStr(env.Payload, "text") ?? "";
        string key = GetStr(env.Payload, "key") ?? "";
        // Enter default (bug C4): auto-Enter only makes sense after typed text — a key-only send
        // (e.g. ctrl_c) should not get a stray Enter appended. An explicit "enter" always wins.
        bool enter = env.Payload.ValueKind == JsonValueKind.Object &&
                     env.Payload.TryGetProperty("enter", out var e)
            ? GetBool(env.Payload, "enter", false)
            : text.Length > 0;

        var bytes = BuildInputBytes(text, key, enter, out var error);
        if (error is not null)
        {
            await SendResponseAsync(env.Id, "pty_send", "Error: " + error);
            return;
        }
        string result = await Task.Run(() => PtySessions.Send(pid, bytes));
        await SendResponseAsync(env.Id, "pty_send", result);
    }

    private async Task HandlePtyReadAsync(QcpEnvelope env)
    {
        if (!OperatingSystem.IsWindows())
        {
            await SendResponseAsync(env.Id, "pty_read", ConPTYNotSupported);
            return;
        }
        int pid = GetInt(env.Payload, "pid", 0);
        int maxBytes = GetInt(env.Payload, "max_bytes", Limits.PtyReadDefaultBytes);
        // Hard cap on the PARAMETER (bughunt iter-3 M2): session logs grow for the whole
        // session's life, so an uncapped read could produce a response larger than the shared
        // frame cap (the harness would kill the connection).
        if (maxBytes > Limits.PtyReadMaxBytes)
        {
            await SendResponseAsync(env.Id, "pty_read",
                $"Error: max_bytes exceeds the allowed cap ({Limits.PtyReadMaxBytes} bytes per call). " +
                "Call pty_read repeatedly or read the session log file.");
            return;
        }
        string result = await Task.Run(() => PtySessions.ReadSince(pid, Math.Max(maxBytes, Limits.PtyReadMinBytes)));
        await SendResponseAsync(env.Id, "pty_read", result);
    }

    private async Task HandlePtyStopAsync(QcpEnvelope env)
    {
        if (!OperatingSystem.IsWindows())
        {
            await SendResponseAsync(env.Id, "pty_stop", ConPTYNotSupported);
            return;
        }
        int pid = GetInt(env.Payload, "pid", 0);
        string result = await Task.Run(() => PtySessions.Stop(pid));
        await SendResponseAsync(env.Id, "pty_stop", result);
    }

    private async Task HandlePtyListAsync(QcpEnvelope env)
    {
        if (!OperatingSystem.IsWindows())
        {
            await SendResponseAsync(env.Id, "pty_list", ConPTYNotSupported);
            return;
        }
        string result = await Task.Run(PtySessions.List);
        await SendResponseAsync(env.Id, "pty_list", result);
    }

    /// <summary>Build input bytes: text (UTF-8, \n→\r) + special key + optional Enter. Ported from the harness console shelf.</summary>
    private static byte[] BuildInputBytes(string text, string key, bool enter, out string? error)
    {
        error = null;
        var buffer = new List<byte>();
        if (text.Length > 0)
        {
            buffer.AddRange(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n").Replace("\n", "\r")));
        }
        if (key.Length > 0)
        {
            if (!TryGetKeyBytes(key, out var keyBytes))
            {
                error = $"unknown key '{key}' (supported: enter, tab, escape, backspace, ctrl_c, ctrl_d, " +
                        "up, down, left, right, home, end, delete, insert, f1-f12)";
                return [];
            }
            buffer.AddRange(keyBytes);
        }
        if (enter)
        {
            buffer.Add(0x0D);
        }
        if (buffer.Count == 0)
        {
            error = "nothing to send (text empty and no key)";
            return [];
        }
        return [.. buffer];
    }

    /// <summary>Special key → terminal bytes (ANSI/VT sequences + control codes). Ported from the harness console shelf.</summary>
    private static bool TryGetKeyBytes(string key, out byte[] bytes)
    {
        static byte[] Seq(params int[] codes)
        {
            var result = new byte[codes.Length];
            for (var i = 0; i < codes.Length; i++)
            {
                result[i] = (byte)codes[i];
            }
            return result;
        }
        const byte Esc = 0x1B;
        bytes = key.ToLowerInvariant() switch
        {
            "enter" => [0x0D],
            "tab" => [0x09],
            "escape" => [Esc],
            "backspace" => [0x08],
            "ctrl_c" => [0x03],
            "ctrl_d" => [0x04],
            "up" => Seq(Esc, '[', 'A'),
            "down" => Seq(Esc, '[', 'B'),
            "right" => Seq(Esc, '[', 'C'),
            "left" => Seq(Esc, '[', 'D'),
            "home" => Seq(Esc, '[', 'H'),
            "end" => Seq(Esc, '[', 'F'),
            "delete" => Seq(Esc, '[', '3', '~'),
            "insert" => Seq(Esc, '[', '2', '~'),
            "f1" => Seq(Esc, 'O', 'P'),
            "f2" => Seq(Esc, 'O', 'Q'),
            "f3" => Seq(Esc, 'O', 'R'),
            "f4" => Seq(Esc, 'O', 'S'),
            "f5" => Seq(Esc, '[', '1', '5', '~'),
            "f6" => Seq(Esc, '[', '1', '7', '~'),
            "f7" => Seq(Esc, '[', '1', '8', '~'),
            "f8" => Seq(Esc, '[', '1', '9', '~'),
            "f9" => Seq(Esc, '[', '2', '0', '~'),
            "f10" => Seq(Esc, '[', '2', '1', '~'),
            "f11" => Seq(Esc, '[', '2', '3', '~'),
            "f12" => Seq(Esc, '[', '2', '4', '~'),
            _ => []
        };
        return bytes.Length > 0;
    }

    // ── Payload param helpers ─────────────────────────────────────────────────────────

    private static string? GetStr(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int GetInt(JsonElement payload, string name, int defaultVal)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i))
                return i;
            // Lenient (bughunt iter-4, BUG 1 defense-in-depth): the harness's tool-call parser
            // delivers every argument as a STRING (the Qwen special-token wire format is text), so a
            // "number"-typed schema param would otherwise silently fall back to the default. Accept
            // numeric strings too. The harness now coerces to schema types as well; this keeps the
            // module robust for any client that sends strings.
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (s is not null)
                {
                    if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ii))
                        return ii;
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd))
                        return (int)dd;
                }
            }
        }
        return defaultVal;
    }

    private static bool GetBool(JsonElement payload, string name, bool defaultVal)
    {
        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            // Lenient (bughunt iter-4, BUG 1): the harness delivers booleans as strings "true"/"false".
            if (v.ValueKind == JsonValueKind.String)
            {
                var s = v.GetString();
                if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
                if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        return defaultVal;
    }
}
