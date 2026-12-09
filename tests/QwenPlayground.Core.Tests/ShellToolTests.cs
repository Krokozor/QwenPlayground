using System.Text;
using QwenPlayground.Core.Detach;
using QwenPlayground.Core.Tools;
using QwenPlayground.Core.Tools.Builtins;

namespace QwenPlayground.Core.Tests;

/// <summary>
/// ShellTool synchronous path + command-string builders. The detach path is covered by
/// ShellDetachTests; here we pin the sync contract: exit code + combined output, the
/// powershell -EncodedCommand wrapper (quoting/non-ASCII safety), the timeout kill with
/// partial-output preservation, and the action=list / empty-command guards.
/// </summary>
public sealed class ShellToolTests : IDisposable
{
    private readonly string _project;
    private readonly string _session;

    public ShellToolTests()
    {
        _project = Path.Combine(Path.GetTempPath(), "qpw_shell_" + Guid.NewGuid().ToString("N"));
        _session = Path.Combine(_project, "session");
        Directory.CreateDirectory(_session);
    }

    public void Dispose()
    {
        DetachManager.Forget(_session);
        try { Directory.Delete(_project, recursive: true); }
        catch (IOException) { /* live processes may hold files — not critical */ }
    }

    private ToolContext Ctx(bool withSession = true) =>
        new(_project, sessionDir: withSession ? _session : null);

    // ── Pure command-string builders (internal, no process spawn) ──

    [Fact]
    public void BuildCommandString_Cmd_IsIdentity()
    {
        Assert.Equal("echo hi", ShellTool.BuildCommandString("echo hi", powershell: false));
    }

    [Fact]
    public void BuildCommandString_Powershell_UsesEncodedCommand_WithProgressSuppressed()
    {
        var cmd = ShellTool.BuildCommandString("echo 'привет мир'", powershell: true);
        const string prefix = "powershell -NoProfile -NonInteractive -EncodedCommand ";
        Assert.StartsWith(prefix, cmd);

        var b64 = cmd[prefix.Length..];
        var decoded = Encoding.Unicode.GetString(Convert.FromBase64String(b64));
        // Progress stream suppressed (avoids CLIXML noise on redirected stdout) + original command intact.
        Assert.Equal("$ProgressPreference='SilentlyContinue'; echo 'привет мир'", decoded);
    }

    [Fact]
    public void PowerShellCommand_PrependsProgressPreference()
    {
        Assert.Equal("$ProgressPreference='SilentlyContinue'; dir", ShellTool.PowerShellCommand("dir"));
    }

    // ── Synchronous execution (real cmd / powershell) ──

    [Fact]
    public async Task Run_Cmd_Echo_ReturnsExitCodeAndOutput()
    {
        var tool = new ShellTool { Command = "echo hello" };
        var result = await tool.ExecuteAsync(Ctx(), CancellationToken.None);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("hello", result);
    }

    [Fact]
    public async Task Run_PowershellInterpreter_ReturnsOutput()
    {
        var tool = new ShellTool { Command = "Write-Output hello-ps", Interpreter = "powershell" };
        var result = await tool.ExecuteAsync(Ctx(), CancellationToken.None);

        Assert.Contains("exit code: 0", result);
        Assert.Contains("hello-ps", result);
    }

    [Fact]
    public async Task Run_NonZeroExit_ReportsCode()
    {
        var tool = new ShellTool { Command = "cmd /c exit 3" };
        var result = await tool.ExecuteAsync(Ctx(), CancellationToken.None);
        Assert.Contains("exit code: 3", result);
    }

    [Fact]
    public async Task Run_Timeout_KillsProcess_AndReportsTimeout()
    {
        // Start-Sleep produces no output → the no-partial-output timeout message.
        var tool = new ShellTool
        {
            Command = "Start-Sleep -Seconds 30",
            Interpreter = "powershell",
            TimeoutSeconds = 2
        };
        var result = await tool.ExecuteAsync(Ctx(), CancellationToken.None);

        Assert.Contains("timeout after 2s", result);
    }

    // ── Guards ──

    [Fact]
    public async Task Run_EmptyCommand_Errors()
    {
        var tool = new ShellTool(); // Command empty, Action defaults to "run"
        var result = await tool.ExecuteAsync(Ctx(), CancellationToken.None);
        Assert.Equal("Error: 'command' is required for action=run", result);
    }

    [Fact]
    public async Task List_WithSession_NoProcesses()
    {
        var tool = new ShellTool { Action = "list" };
        var result = await tool.ExecuteAsync(Ctx(withSession: true), CancellationToken.None);
        Assert.Equal("no tracked processes", result);
    }

    [Fact]
    public async Task List_WithoutSession_Errors()
    {
        var tool = new ShellTool { Action = "list" };
        var result = await tool.ExecuteAsync(Ctx(withSession: false), CancellationToken.None);
        Assert.Equal("no session context — cannot list detached processes", result);
    }
}
