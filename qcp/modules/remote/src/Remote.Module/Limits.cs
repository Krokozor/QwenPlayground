using Qcp.Shared;

namespace Remote.Module;

/// <summary>
/// Every module-internal limit and default in ONE place (bughunt iter-2: the "important
/// numbers" were scattered as private consts across 8 files; several diverged from what the
/// README/docs promised). Protocol-level caps that cross the wire boundary live in
/// <see cref="QcpProtocolLimits"/> (shared with the harness) — this class is for the
/// module's OWN policies only.
///
/// The values are pinned by Remote.Module.Tests (LimitsTests) — a careless edit fails the
/// build instead of silently changing behaviour.
/// </summary>
public static class Limits
{
    // ── shell tool ─────────────────────────────────────────────────────────────────────
    /// <summary>Default shell timeout when the caller omits it (seconds).</summary>
    public const int ShellDefaultTimeoutSec = 120;

    /// <summary>Upper bound for a single shell invocation's timeout (seconds).</summary>
    public const int ShellMaxTimeoutSec = 3600;

    /// <summary>Upper bound for stdout/stderr kept from one shell invocation (bytes).</summary>
    public const int ShellMaxOutputBytes = 10 * 1024 * 1024; // 10 MB

    /// <summary>
    /// Bounded drain deadline for the shell output readers AFTER the process exits
    /// (seconds). Bughunt iter-3 H1: a background grandchild may inherit the output
    /// pipe, so EOF never arrives even though the process itself exited — the handler
    /// waits at most this long, then returns a snapshot of the partial output instead
    /// of blocking the connection's request queue forever.
    /// </summary>
    public const int ShellDrainTimeoutSec = 5;

    // ── file tools ─────────────────────────────────────────────────────────────────────
    /// <summary>read_file default size cap (bytes).</summary>
    public const int ReadDefaultMaxBytes = 1_000_000; // 1 MB

    /// <summary>grep default max results.</summary>
    public const int GrepDefaultMaxResults = 100;

    /// <summary>
    /// Regex match timeout for grep (seconds). A pathological pattern ((a+)+$) would
    /// otherwise spin forever — requests are sequential per connection, so one bad regex
    /// would hang the WHOLE channel (bughunt iter-2 H2).
    /// </summary>
    public const int GrepMatchTimeoutSec = 5;

    /// <summary>list_dir / glob entry caps.</summary>
    public const int ListMaxEntries = 500;
    public const int GlobMaxResults = 500;

    /// <summary>read_file binary probe: first N bytes are scanned for a NUL byte.</summary>
    public const int ReadBinaryProbeBytes = 8192;

    /// <summary>grep binary probe: first N bytes of a file are scanned for a NUL byte.</summary>
    public const int GrepBinaryProbeBytes = 1024;

    /// <summary>grep: matched lines are truncated to this many chars in the output.</summary>
    public const int GrepLineTruncateChars = 300;

    /// <summary>
    /// grep: hard cap on a single line's length (chars). A minified single-line file must not
    /// become a giant string (bughunt iter-2 L5); overlong lines are truncated for matching.
    /// </summary>
    public const int GrepMaxLineChars = 1_000_000;

    /// <summary>
    /// Hard cap on read_file's max_bytes PARAMETER (bytes). The response text is JSON-escaped
    /// into a frame that must fit the shared frame cap (64 MB) even under worst-case escaping
    /// (bughunt iter-3 M1); larger files go through get_file. The response-layer guard in
    /// SendResponseAsync is the final safety net.
    /// </summary>
    public const int ReadMaxAllowedBytes = 16 * 1024 * 1024; // 16 MB

    /// <summary>Hard cap on grep's max_results PARAMETER (bughunt iter-3 M5).</summary>
    public const int GrepMaxResultsAllowed = 1000;

    /// <summary>
    /// TOTAL time budget for one grep search (seconds). GrepMatchTimeoutSec bounds each
    /// IsMatch call; this bounds the whole search — a pattern costing ~4.9 s per line over
    /// thousands of lines must not spin for hours while blocking the connection's request
    /// queue (bughunt iter-3 M5).
    /// </summary>
    public const int GrepTotalTimeoutSec = 30;

    /// <summary>
    /// Match timeout for the regex GlobMatcher generates (seconds). Glob patterns are user
    /// input just like grep patterns — a pathological one (*a*a*a*…x) backtracks
    /// catastrophically. Bughunt iter-2 H2 fixed this for grep; iter-3 H2 found the same
    /// family in glob (confirmed empirically: >150 s without a timeout).
    /// </summary>
    public const int GlobMatchTimeoutSec = 5;

    // ── file transfer (get_file / put_file) ────────────────────────────────────────────
    /// <summary>
    /// Upper bound for a single transferred file. Must stay below the shared frame cap
    /// (<see cref="QcpProtocolLimits.MaxFramePayloadBytes"/>) with room for the BIN-frame
    /// overhead (3 bytes + id) and, for put_file, the base64 inflation inside the JSON
    /// envelope — enforced by LimitsTests.
    /// </summary>
    public const long MaxTransferBytes = 40L * 1024 * 1024; // 40 MB

    // ── handshake (R6a) ────────────────────────────────────────────────────────────────
    /// <summary>
    /// How long a token-gated handshake waits for the client's auth frame. Shared protocol
    /// constant: it MUST stay below the harness's capabilities timeout
    /// (<see cref="QcpProtocolLimits.HarnessHandshakeTimeoutSeconds"/>), so the module's
    /// auth-error frame reaches a waiting harness in time.
    /// </summary>
    public static readonly TimeSpan AuthTimeout =
        TimeSpan.FromSeconds(QcpProtocolLimits.ModuleAuthTimeoutSeconds);

    // ── PTY (ConPTY) ───────────────────────────────────────────────────────────────────
    /// <summary>pty_read default max_bytes per call.</summary>
    public const int PtyReadDefaultBytes = 65536;

    /// <summary>pty_read max_bytes floor (smaller values are raised to this).</summary>
    public const int PtyReadMinBytes = 256;

    /// <summary>
    /// Hard cap on pty_read's max_bytes PARAMETER (bytes). Session logs grow for the whole
    /// session's life, so an uncapped read could produce a response larger than the shared
    /// frame cap (64 MB) — the harness would reject it and kill the connection (bughunt
    /// iter-3 M2). Read in repeated calls or from the log file instead.
    /// </summary>
    public const int PtyReadMaxBytes = 4 * 1024 * 1024; // 4 MB

    /// <summary>
    /// pty log retention (days). Logs older than this (by LastWriteTime) are deleted during
    /// session cleanup — an ACTIVE session's log is always freshly written, so only logs of
    /// dead sessions expire. Bounds disk usage on long-running modules (bughunt iter-3 M2).
    /// </summary>
    public const int PtyLogRetentionDays = 7;

    /// <summary>pty_start immediate-crash detection window (milliseconds).</summary>
    public const int PtyCrashDetectMs = 1500;

    // ── WebUI ──────────────────────────────────────────────────────────────────────────
    /// <summary>GET /api/audit default limit.</summary>
    public const int AuditDefaultLimit = 40;

    /// <summary>GET /api/audit limit clamp (min 1, max this).</summary>
    public const int AuditMaxLimit = 200;

    /// <summary>ReadAudit reads at most this many tail bytes of audit.log.</summary>
    public const int AuditTailBytes = 256 * 1024;

    // ── gate ───────────────────────────────────────────────────────────────────────────
    /// <summary>In-memory gate event ring size (WebUI "Управление" tab).</summary>
    public const int GateEventRingSize = 100;

    /// <summary>
    /// Maximum number of concurrent QCP connections (TCP + WS combined). Each connection
    /// costs a task + handshake state, and unauthenticated ones hold resources for up to
    /// the 10 s auth timeout. The harness holds 1–2, so this cap never bites legitimate
    /// use — it prevents resource exhaustion (e.g. via the tunnel in free-entry mode;
    /// bughunt iter-3 L9). Rejected connections are logged as gate events.
    /// </summary>
    public const int MaxConnections = 16;

    // ── desktop (wheel) ────────────────────────────────────────────────────────────────
    /// <summary>Win32 wheel units per logical notch (120 = one wheel click).</summary>
    public const int WheelNotchUnits = 120;

    /// <summary>Max wheel units per single mouse_event (apps stay smooth, no clamping).</summary>
    public const int WheelMaxPerEvent = 120 * 10; // 10 notches

    /// <summary>
    /// Upper bound on virtual-screen pixel count for screenshots. The Bitmap is allocated as
    /// w×h×4 bytes BEFORE the PNG size check runs, so an abnormal virtual desktop (e.g.
    /// 32K×32K = 4 GB raw) would OOM the module before the graceful refusal kicks in
    /// (bughunt iter-3 L5). 100 M pixels ≈ 400 MB raw — covers 8K×4K (33 M) with headroom.
    /// </summary>
    public const long MaxScreenshotPixels = 100_000_000;
}