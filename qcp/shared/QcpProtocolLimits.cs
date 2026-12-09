namespace Qcp.Shared;

/// <summary>
/// Protocol-level constants shared by EVERY QCP implementation (harness + modules).
///
/// Single source of truth: each side COMPILES THIS FILE (it is linked into the csproj via
/// <c>&lt;Compile Include="...\QcpProtocolLimits.cs" /&gt;</c>), so the values can never
/// diverge between a module and the harness. Anything that crosses the wire boundary —
/// frame kinds, size caps, mime tags, handshake-timeout invariants — lives here, NOT as
/// private consts inside one side.
///
/// History (why this file exists): the remote module's QcpStreamIO capped frames at 128 MB
/// while the harness's QcpFrame rejected anything above 64 MB — a screenshot between the
/// two caps would kill the connection (bughunt iteration 2, H1). Two copies of a number
/// written twice = one of them eventually wrong.
///
/// Values are pinned by unit tests on both sides (Remote.Module.Tests / Core.Tests), so a
/// careless edit here fails the build instead of breaking a deployment in the field.
/// </summary>
public static class QcpProtocolLimits
{
    // ── Framing (QCP-MODULE.md §2) ─────────────────────────────────────────────────────

    /// <summary>Frame kind byte: JSON envelope frame.</summary>
    public const byte KindJson = 0x01;

    /// <summary>Frame kind byte: binary frame (mime + id + raw).</summary>
    public const byte KindBin = 0x02;

    /// <summary>Frame header size: 4-byte LE payload length + 1-byte kind.</summary>
    public const int HeaderSize = 5;

    /// <summary>
    /// Hard cap on ONE frame's payload (both directions, both sides). A frame larger than
    /// this is a protocol error — the peer refuses it and closes the connection.
    /// 64 MB: the largest legitimate payload is a 40 MB file transfer (get_file/put_file)
    /// plus BIN-frame overhead, or a full-virtual-screen PNG screenshot.
    /// </summary>
    public const int MaxFramePayloadBytes = 64 * 1024 * 1024;

    // ── MIME tags (QCP-MODULE.md §2.2 / §4.1) ──────────────────────────────────────────

    public const int MimeUnknown = 0;
    public const int MimePng = 1;
    public const int MimeGlb = 2;
    public const int MimeObj = 3;
    public const int MimeStl = 4;
    public const int MimeTxt = 5;

    // ── Handshake timeouts (cross-boundary invariants) ─────────────────────────────────
    //
    // The invariant that matters: a token-gated module must give up on a silent peer
    // BEFORE the harness gives up waiting for capabilities — otherwise the module's
    // informative auth-error frame arrives after the harness already timed out.
    //   ModuleAuthTimeout (10 s) < HarnessHandshakeTimeout (15 s)   — enforced by tests.

    /// <summary>How long a token-gated module waits for the client's auth frame (module side).</summary>
    public const int ModuleAuthTimeoutSeconds = 10;

    /// <summary>How long the harness waits for the module's capabilities frame (harness side).</summary>
    public const int HarnessHandshakeTimeoutSeconds = 15;

    /// <summary>
    /// How long the harness waits for BIN frames referenced by a response's binary_refs
    /// (harness side). After the timeout the response completes without the binaries.
    /// </summary>
    public const int HarnessBinaryWaitTimeoutSeconds = 10;
}