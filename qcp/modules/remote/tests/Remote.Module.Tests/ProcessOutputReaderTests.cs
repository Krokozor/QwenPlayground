using Xunit;
using System.Text;

namespace Remote.Module.Tests;

/// <summary>
/// ProcessOutputReader (bug B4): the capped reader keeps at most the cap of text but drains
/// the rest, so a command spewing gigabytes can neither OOM the module nor block the child.
/// </summary>
public class ProcessOutputReaderTests
{
    private static StreamReader ReaderOf(string text) =>
        new(new MemoryStream(Encoding.UTF8.GetBytes(text)), Encoding.UTF8, detectEncodingFromByteOrderMarks: false);

    [Fact]
    public async Task SmallOutputIsKeptWhole()
    {
        var captured = await ProcessOutputReader.ReadCappedAsync(ReaderOf("hello\nworld"), 1024);
        Assert.Equal("hello\nworld", captured.Text);
        Assert.False(captured.Truncated);
    }

    [Fact]
    public async Task LargeOutputIsCappedAndFlagged()
    {
        string text = new('x', 10_000);
        var captured = await ProcessOutputReader.ReadCappedAsync(ReaderOf(text), 100);
        Assert.Equal(100, captured.Text.Length);
        Assert.Equal(new string('x', 100), captured.Text);
        Assert.True(captured.Truncated);
    }

    [Fact]
    public async Task ExactCapIsNotTruncated()
    {
        string text = "abcde";
        var captured = await ProcessOutputReader.ReadCappedAsync(ReaderOf(text), 5);
        Assert.Equal("abcde", captured.Text);
        Assert.False(captured.Truncated);
    }

    [Fact]
    public async Task EmptyOutput()
    {
        var captured = await ProcessOutputReader.ReadCappedAsync(ReaderOf(""), 100);
        Assert.Equal("", captured.Text);
        Assert.False(captured.Truncated);
    }

    [Fact]
    public async Task MultibyteTextSurvivesTheCap()
    {
        string text = "привет мир, это юникод"; // Cyrillic = 2 bytes/char in UTF-8
        var captured = await ProcessOutputReader.ReadCappedAsync(ReaderOf(text), 7);
        Assert.Equal("привет ", captured.Text);
        Assert.True(captured.Truncated);
    }

    // ── CappedCapture (bughunt iter-3 H1): observable mid-flight ──────────────────────

    [Fact]
    public async Task CappedCaptureRunCompletesAndMatchesReadCapped()
    {
        var cap = new ProcessOutputReader.CappedCapture(100);
        var captured = await cap.RunAsync(ReaderOf(new string('y', 250)));
        Assert.Equal(100, captured.Text.Length);
        Assert.True(captured.Truncated);
        // Snapshot after RunAsync is consistent with the returned value.
        Assert.Equal(captured.Text, cap.Snapshot().Text);
    }

    [Fact]
    public async Task CappedCaptureSnapshotsPartialOutputWhilePipeHeldOpen()
    {
        // Bughunt iter-3 H1 (integration): a background grandchild inherits the output pipe,
        // so EOF never arrives after the parent exits. The capture must still hand out the
        // parent's output via Snapshot() while RunAsync is blocked — this is what lets the
        // shell handler answer instead of blocking the request queue forever.
        if (!OperatingSystem.IsWindows()) return; // cmd / start specific
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("echo HELLO_FROM_PARENT & start /b cmd /c ping -n 30 127.0.0.1 >nul");

        using var proc = new System.Diagnostics.Process { StartInfo = psi };
        proc.Start();
        var cap = new ProcessOutputReader.CappedCapture(1024 * 1024);
        var runTask = Task.Run(() => cap.RunAsync(proc.StandardOutput));

        await proc.WaitForExitAsync(); // parent exits fast; the grandchild holds the pipe
        await Task.Delay(500);          // let the reader drain what the parent printed

        var snap = cap.Snapshot();
        Assert.Contains("HELLO_FROM_PARENT", snap.Text);

        // Cleanup: kill the tree so the pipe closes and RunAsync finishes.
        try { proc.Kill(entireProcessTree: true); } catch { /* best effort */ }
        try { await runTask; } catch { /* stream disposed on kill — fine */ }
    }
}
