using Qcp.Shared;
using Remote.Module.Protocol;
using Xunit;

namespace Remote.Module.Tests;

/// <summary>
/// Pins the SHARED protocol constants (qcp/shared/QcpProtocolLimits.cs — compiled into both
/// the module and the harness) and the cross-boundary invariants they encode. A careless edit
/// to the shared file fails here instead of breaking a deployment in the field
/// (bughunt iter-2: the module capped frames at 128 MB while the harness rejected >64 MB — H1).
/// </summary>
public class ProtocolLimitsTests
{
    [Theory]
    [InlineData("json kind", QcpProtocolLimits.KindJson, 0x01)]
    [InlineData("bin kind", QcpProtocolLimits.KindBin, 0x02)]
    public void FrameKinds(string what, byte actual, byte expected) =>
        Assert.True(actual == expected, $"{what}: expected {expected}, got {actual}");

    [Fact]
    public void HeaderSizeIsFive() => Assert.Equal(5, QcpProtocolLimits.HeaderSize);

    [Fact]
    public void FrameCapIs64Mb() =>
        Assert.Equal(64 * 1024 * 1024, QcpProtocolLimits.MaxFramePayloadBytes);

    [Theory]
    [InlineData("unknown", QcpProtocolLimits.MimeUnknown, 0)]
    [InlineData("png", QcpProtocolLimits.MimePng, 1)]
    [InlineData("glb", QcpProtocolLimits.MimeGlb, 2)]
    [InlineData("obj", QcpProtocolLimits.MimeObj, 3)]
    [InlineData("stl", QcpProtocolLimits.MimeStl, 4)]
    [InlineData("txt", QcpProtocolLimits.MimeTxt, 5)]
    public void MimeTags(string what, int actual, int expected) =>
        Assert.True(actual == expected, $"{what}: expected {expected}, got {actual}");

    /// <summary>The module's QcpStreamIO must expose the SAME cap as the shared constant —
    /// one number, one source (H1: the two sides used to disagree, 128 vs 64 MB).</summary>
    [Fact]
    public void StreamIoCapEqualsSharedConstant() =>
        Assert.Equal(QcpProtocolLimits.MaxFramePayloadBytes, QcpStreamIO.MaxFrameBytes);

    [Fact]
    public void StreamIoKindsEqualSharedConstants()
    {
        Assert.Equal(QcpProtocolLimits.KindJson, QcpStreamIO.KindJson);
        Assert.Equal(QcpProtocolLimits.KindBin, QcpStreamIO.KindBin);
    }

    /// <summary>
    /// A token-gated module must give up on a silent peer BEFORE the harness gives up waiting
    /// for capabilities — otherwise the module's auth-error frame arrives after the timeout.
    /// </summary>
    [Fact]
    public void AuthTimeoutIsBelowHarnessHandshakeTimeout() =>
        Assert.True(QcpProtocolLimits.ModuleAuthTimeoutSeconds < QcpProtocolLimits.HarnessHandshakeTimeoutSeconds,
            $"module auth timeout ({QcpProtocolLimits.ModuleAuthTimeoutSeconds}s) must be < harness handshake timeout " +
            $"({QcpProtocolLimits.HarnessHandshakeTimeoutSeconds}s)");

    [Fact]
    public void ModuleAuthTimeoutMatchesSharedConstant() =>
        Assert.Equal(TimeSpan.FromSeconds(QcpProtocolLimits.ModuleAuthTimeoutSeconds), Limits.AuthTimeout);

    /// <summary>
    /// A 40 MB transfer + BIN-frame overhead (3 bytes + id) + JSON envelope inflation must fit
    /// inside the shared frame cap — otherwise get_file/put_file would produce frames the
    /// harness rejects (H1 class of bug).
    /// </summary>
    [Fact]
    public void TransferCapFitsInsideFrameCap()
    {
        long overhead = 3 + 16; // BIN header + a generous id length
        long base64Inflation = (Limits.MaxTransferBytes * 4 + 2) / 3 + 4096; // + JSON envelope slack
        Assert.True(Limits.MaxTransferBytes + overhead < QcpProtocolLimits.MaxFramePayloadBytes,
            "raw transfer must fit in a frame");
        Assert.True(base64Inflation < QcpProtocolLimits.MaxFramePayloadBytes,
            "base64-inflated put_file envelope must fit in a frame");
    }

    /// <summary>Internal Limits sanity (the consolidated "important numbers").</summary>
    [Theory]
    [InlineData("shell default timeout", Limits.ShellDefaultTimeoutSec, 120)]
    [InlineData("shell max timeout", Limits.ShellMaxTimeoutSec, 3600)]
    [InlineData("shell max output", Limits.ShellMaxOutputBytes, 10 * 1024 * 1024)]
    [InlineData("shell drain timeout", Limits.ShellDrainTimeoutSec, 5)]
    [InlineData("read default max", Limits.ReadDefaultMaxBytes, 1_000_000)]
    [InlineData("read max allowed", Limits.ReadMaxAllowedBytes, 16 * 1024 * 1024)]
    [InlineData("grep default results", Limits.GrepDefaultMaxResults, 100)]
    [InlineData("grep max results allowed", Limits.GrepMaxResultsAllowed, 1000)]
    [InlineData("grep match timeout", Limits.GrepMatchTimeoutSec, 5)]
    [InlineData("grep total timeout", Limits.GrepTotalTimeoutSec, 30)]
    [InlineData("glob match timeout", Limits.GlobMatchTimeoutSec, 5)]
    [InlineData("list max entries", Limits.ListMaxEntries, 500)]
    [InlineData("glob max results", Limits.GlobMaxResults, 500)]
    [InlineData("max transfer", Limits.MaxTransferBytes, 40L * 1024 * 1024)]
    [InlineData("pty read default", Limits.PtyReadDefaultBytes, 65536)]
    [InlineData("pty read min", Limits.PtyReadMinBytes, 256)]
    [InlineData("pty read max", Limits.PtyReadMaxBytes, 4 * 1024 * 1024)]
    [InlineData("pty log retention", Limits.PtyLogRetentionDays, 7)]
    [InlineData("pty crash detect", Limits.PtyCrashDetectMs, 1500)]
    [InlineData("audit default limit", Limits.AuditDefaultLimit, 40)]
    [InlineData("audit max limit", Limits.AuditMaxLimit, 200)]
    [InlineData("audit tail", Limits.AuditTailBytes, 256 * 1024)]
    [InlineData("gate event ring", Limits.GateEventRingSize, 100)]
    [InlineData("max connections", Limits.MaxConnections, 16)]
    [InlineData("wheel notch", Limits.WheelNotchUnits, 120)]
    [InlineData("wheel max per event", Limits.WheelMaxPerEvent, 1200)]
    [InlineData("max screenshot pixels", Limits.MaxScreenshotPixels, 100_000_000)]
    public void LimitsPinValues(string what, long actual, long expected) =>
        Assert.True(actual == expected, $"{what}: expected {expected}, got {actual}");

    /// <summary>FileOps public consts stay in sync with Limits (aliases, not copies).</summary>
    [Fact]
    public void FileOpsConstsAliasLimits()
    {
        Assert.Equal(Limits.ReadDefaultMaxBytes, FileOps.DefaultReadMaxBytes);
        Assert.Equal(Limits.GrepDefaultMaxResults, FileOps.DefaultGrepMaxResults);
        Assert.Equal(Limits.ListMaxEntries, FileOps.MaxListEntries);
        Assert.Equal(Limits.GlobMaxResults, FileOps.MaxGlobResults);
    }
}