using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Remote.Module;

/// <summary>
/// A process on a pseudo-console (Windows ConPTY, Win10 1809+). The process has a "real
/// terminal" — ReadConsole ("press any key"), stdin reading and screen rendering all work.
/// .NET ProcessStartInfo cannot hand over a pseudo-console, so we call CreateProcessW directly
/// (P/Invoke) with the PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE attribute.
///
/// Ported from the harness's PtyProcess (src/QwenPlayground.Core/Detach) for the remote module
/// (R4). The only change is the namespace and where the log lives (the caller passes logPath,
/// which the remote module points at %LOCALAPPDATA%\RemoteQcp\).
///
/// IMPORTANT (Win32 semantics): CreatePseudoConsole returns an HRESULT, NOT a BOOL:
/// 0 (S_OK) = success, non-zero = error. Do not read GetLastError on success — the API makes
/// internal calls that legitimately leave 122 (ERROR_INSUFFICIENT_BUFFER).
///
/// Topology (official Microsoft Console-Docs sample):
///   pipeIn:  we write input → inW → (pipe) → inR = PTY's hInput
///   pipeOut: PTY writes the screen → outW = PTY's hOutput → (pipe) → outR — we read from this
///   child:   bound to the PTY via the PSEUDOCONSOLE attribute (std handles NOT used)
///   After CreateProcess the parent closes the PTY-owned ends (inR, outW); we work with
///   inW (input) and outR (output).
///
/// Input: bytes are decoded by the PTY using the console's INPUT code page. pty_start sets UTF-8
/// (cmd → chcp 65001), so we send UTF-8.
/// </summary>
public sealed class PtyProcess : IDisposable
{
    // ── Win32 ──────────────────────────────────────────────────────────────────────────

    /// <summary>Win32 COORD: SHORT X, SHORT Y (2 bytes each). Passed by value.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    /// <summary>
    /// STARTUPINFOEX (expanded): STARTUPINFO + lpAttributeList. For ConPTY we fill only cb and
    /// lpAttributeList; std handles are untouched (binding is via the attribute).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SECURITY_ATTRIBUTES
    {
        public int nLength;
        public IntPtr lpSecurityDescriptor;
        public int bInheritHandle;
    }

    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;
    private const uint STARTF_USESTDHANDLES = 0x00000100;
    private const int PipeBufferSize = 1024 * 1024; // 1 MB, like ConPtyShell

    // HRESULT API: no SetLastError — GetLastError is invalid here.
    [DllImport("kernel32.dll")]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint dwFlags, out IntPtr phPC);

    [DllImport("kernel32.dll")]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr hReadPipe, out IntPtr hWritePipe, IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, out int lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, uint attribute, IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        string lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr hFile, byte[] lpBuffer, int nNumberOfBytesToRead, out int lpNumberOfBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(IntPtr hFile, byte[] lpBuffer, int nNumberOfBytesToWrite, out int lpNumberOfBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // ── State ──────────────────────────────────────────────────────────────────────────

    private readonly IntPtr _pty;
    private readonly IntPtr _inputWrite;   // we write input here (WriteFile)
    private readonly IntPtr _outputRead;    // reader reads the screen from here (ReadFile)
    private readonly IntPtr _hProcess;
    private readonly FileStream _log;
    private Task? _reader;
    private bool _disposed;
    private readonly object _disposedLock = new();

    public int Pid { get; }
    public string LogPath { get; }

    private PtyProcess(IntPtr pty, IntPtr inputWrite, IntPtr outputRead, IntPtr hProcess,
        int pid, string logPath, FileStream log)
    {
        _pty = pty;
        _inputWrite = inputWrite;
        _outputRead = outputRead;
        _hProcess = hProcess;
        Pid = pid;
        LogPath = logPath;
        _log = log;
    }

    /// <summary>
    /// Start a command on a pseudo-console (size 200x50); output goes to logPath (created).
    /// </summary>
    public static PtyProcess Start(string commandLine, string workingDir, string logPath)
    {
        // Inheritable pipes with a 1 MB buffer (like ConPtyShell): ConPTY requires them.
        var sa = new SECURITY_ATTRIBUTES
        {
            nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
            bInheritHandle = 1,
            lpSecurityDescriptor = IntPtr.Zero
        };
        IntPtr saPtr = Marshal.AllocHGlobal(Marshal.SizeOf<SECURITY_ATTRIBUTES>());
        Marshal.StructureToPtr(sa, saPtr, false);
        try
        {
            return StartInner(commandLine, workingDir, logPath, saPtr);
        }
        finally
        {
            Marshal.FreeHGlobal(saPtr);
        }
    }

    private static PtyProcess StartInner(string commandLine, string workingDir, string logPath, IntPtr saPtr)
    {
        if (!CreatePipe(out var inR, out var inW, saPtr, (uint)PipeBufferSize))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (input)");
        }
        if (!CreatePipe(out var outR, out var outW, saPtr, (uint)PipeBufferSize))
        {
            CloseHandle(inR);
            CloseHandle(inW);
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe (output)");
        }

        // HRESULT: 0 = S_OK = success.
        var hr = CreatePseudoConsole(new COORD { X = 200, Y = 50 }, inR, outW, 0, out var pty);
        if (hr != 0)
        {
            CloseHandle(inR);
            CloseHandle(inW);
            CloseHandle(outR);
            CloseHandle(outW);
            Marshal.ThrowExceptionForHR(hr);
        }

        // PSEUDOCONSOLE attribute: binds the child to the pseudo-console.
        // The first call with NULL is expected to FAIL (ERROR_INSUFFICIENT_BUFFER) but sets
        // attrSize to the required size — which must not be overwritten.
        int attrSize;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, out attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        bool childStarted = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, out attrSize) ||
                !UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, pty, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "proc-thread attribute (pseudoconsole)");
            }

            // STARTF_USESTDHANDLES with null handles (DHowett fix, terminal#15814): when the
            // parent's output is redirected (to a pipe/file), the child would otherwise inherit
            // the redirected default handles instead of the pseudo-console. The flag with
            // null handles forces it NOT to inherit them — so stdout/stdin go to the PTY.
            var si = new STARTUPINFOEX
            {
                cb = Marshal.SizeOf<STARTUPINFOEX>(),
                dwFlags = STARTF_USESTDHANDLES,
                lpAttributeList = attrList
            };
            if (!CreateProcessW(
                    null, commandLine, IntPtr.Zero, IntPtr.Zero,
                    bInheritHandles: false, EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, workingDir,
                    ref si, out var pi))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW: {commandLine}");
            }
            childStarted = true;

            // The PTY-owned pipe ends (inR, outW) are no longer needed by the parent.
            CloseHandle(inR);
            CloseHandle(outW);

            FileStream log;
            try
            {
                log = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            }
            catch
            {
                // Bughunt iter-3 (L2-adjacent): the child is ALREADY running — a failure here
                // must not orphan it, and must not leak the handles (the held process handle
                // would pin the PID forever). Kill the tree, close everything, rethrow.
                try { using var p = Process.GetProcessById(pi.dwProcessId); if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                try { ClosePseudoConsole(pty); } catch { }
                try { CloseHandle(inW); } catch { }
                try { CloseHandle(outR); } catch { }
                try { CloseHandle(pi.hProcess); } catch { }
                try { CloseHandle(pi.hThread); } catch { }
                throw;
            }
            var ptyProcess = new PtyProcess(pty, inW, outR, pi.hProcess, pi.dwProcessId, logPath, log);
            ptyProcess._reader = Task.Run(ptyProcess.ReaderLoop);
            CloseHandle(pi.hThread);
            return ptyProcess;
        }
        catch
        {
            // Bug M2: on a failure BEFORE the child started, the PTY and all four pipe handles
            // are still ours — close them (the old code leaked them on every error path).
            if (!childStarted)
            {
                try { ClosePseudoConsole(pty); } catch { /* best effort */ }
                try { CloseHandle(inR); } catch { /* best effort */ }
                try { CloseHandle(inW); } catch { /* best effort */ }
                try { CloseHandle(outR); } catch { /* best effort */ }
                try { CloseHandle(outW); } catch { /* best effort */ }
            }
            throw;
        }
        finally
        {
            DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
        }
    }

    /// <summary>Screen → log (blocking ReadFile on a background thread; ends with EOF after ClosePseudoConsole).</summary>
    private void ReaderLoop()
    {
        var buffer = new byte[16 * 1024];
        while (true)
        {
            if (!ReadFile(_outputRead, buffer, buffer.Length, out var read, IntPtr.Zero) || read == 0)
            {
                break;
            }
            lock (_log)
            {
                try
                {
                    _log.Write(buffer, 0, read);
                    _log.Flush();
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Type into the process's terminal (PTY input). Bytes are UTF-8 (see class doc).</summary>
    public void Send(byte[] bytes)
    {
        lock (_disposedLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
        }
        if (!WriteFile(_inputWrite, bytes, bytes.Length, out _, IntPtr.Zero))
        {
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"WriteFile (PTY input, pid {Pid})");
        }
    }

    public void Dispose()
    {
        lock (_disposedLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }
        // ClosePseudoConsole terminates the child process tree and the PTY; a final frame may
        // arrive on outR — the reader must drain it, so we close outR AFTER the reader.
        try
        {
            ClosePseudoConsole(_pty);
        }
        catch
        {
            // already closed
        }
        try
        {
            CloseHandle(_inputWrite); // unblock any pending Send
        }
        catch
        {
        }
        // Let the reader drain output before EOF. If it does NOT finish in time, do NOT close
        // the handle underneath it — CloseHandle on a handle another thread is blocked in
        // ReadFile on is a use-after-close race (the value may be recycled by the OS for a
        // different kernel object). An orphaned handle is the lesser evil (bughunt iter-3 L3).
        bool readerFinished = true;
        try
        {
            readerFinished = _reader?.Wait(2000) ?? true;
        }
        catch
        {
        }
        if (readerFinished)
        {
            try { CloseHandle(_outputRead); }
            catch
            {
            }
        }
        try
        {
            lock (_log)
            {
                _log.Dispose();
            }
        }
        catch
        {
            // log already closed
        }
        try
        {
            CloseHandle(_hProcess);
        }
        catch
        {
        }
    }
}