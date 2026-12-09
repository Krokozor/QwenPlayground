using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QwenPlayground.Core.Detach;

/// <summary>
/// Процесс на псевдоконсоли (Windows ConPTY, Win10 1809+). У процесса «настоящий
/// терминал» — ReadConsole («нажмите любую клавишу»), stdin-чтение и экранная отрисовка
/// работают. .NET ProcessStartInfo не умеет передать псевдоконсоль, поэтому CreateProcessW
/// напрямую (P/Invoke) с атрибутом PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE.
///
/// ВАЖНО (семантика Win32): CreatePseudoConsole возвращает HRESULT, а НЕ BOOL:
/// 0 (S_OK) = успех, ненулевой = ошибка. GetLastError при успехе читать нельзя — внутри
/// API идут служебные вызовы, штатно оставляющие 122 (ERROR_INSUFFICIENT_BUFFER).
///
/// Топология (официальный sample Microsoft Console-Docs):
///   pipeIn:  мы пишем ввод → inW → (пайп) → inR = hInput PTY
///   pipeOut: PTY пишет экран → outW = hOutput PTY → (пайп) → outR — читаем мы
///   ребёнок: привязан к PTY атрибутом PSEUDOCONSOLE (std-хэндлы НЕ используются)
///   После CreateProcess закрываем в родителе стороны, отданные PTY (inR, outW);
///   работаем с inW (ввод) и outR (вывод).
///
/// Ввод: байты декодируются PTY в кодировке ВВОДА консоли. pty_start выставляет UTF-8
/// (cmd — chcp 65001, powershell — Console.InputEncoding), поэтому шлём UTF-8.
/// </summary>
public sealed class PtyProcess : IDisposable
{
    // ── Win32 ──────────────────────────────────────────────────────────────────────────

    /// <summary>Win32 COORD: SHORT X, SHORT Y (по 2 байта). Передаётся по значению.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    /// <summary>
    /// STARTUPINFOEX (развёрнут): STARTUPINFO + lpAttributeList. Для ConPTY заполняем
    /// только cb и lpAttributeList; std-хэндлы не трогаем (привязка — через атрибут).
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
    private const int PipeBufferSize = 1024 * 1024; // 1 МБ, как в ConPtyShell

    // HRESULT-API: без SetLastError — GetLastError тут невалиден.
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

    // ── Состояние ──────────────────────────────────────────────────────────────────────

    private readonly IntPtr _pty;
    private readonly IntPtr _inputWrite;   // сюда пишем ввод (WriteFile)
    private readonly IntPtr _outputRead;    // reader читает экран (ReadFile)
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
    /// Запустить команду на псевдоконсоли (размер 200x50), вывод — в logPath (создаётся).
    /// </summary>
    public static PtyProcess Start(string commandLine, string workingDir, string logPath)
    {
        // Inheritable-пайпы с буфером 1 МБ (как в ConPtyShell): ConPTY их требует.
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

        // HRESULT: 0 = S_OK = успех.
        var hr = CreatePseudoConsole(new COORD { X = 200, Y = 50 }, inR, outW, 0, out var pty);
        if (hr != 0)
        {
            CloseHandle(inR);
            CloseHandle(inW);
            CloseHandle(outR);
            CloseHandle(outW);
            Marshal.ThrowExceptionForHR(hr);
        }

        // Атрибут PSEUDOCONSOLE: привязывает ребёнка к псевдоконсоли.
        // Первый вызов с NULL ожидаемо FAIL (ERROR_INSUFFICIENT_BUFFER), но при этом
        // ставит в attrSize требуемый размер — его нельзя затирает.
        int attrSize;
        InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, out attrSize);
        var attrList = Marshal.AllocHGlobal(attrSize);
        PROCESS_INFORMATION pi = default;
        bool started = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, out attrSize) ||
                !UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE, pty, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "proc-thread attribute (pseudoconsole)");
            }

            // STARTF_USESTDHANDLES с null-хэндлами (фикс DHowett, terminal#15814): когда вывод
            // родителя перенаправлен (в пайп/файл), ребёнок иначе наследует перенаправленные
            // дефолтные хэндлы вместо псевдоконсоли. Флаг с null-хэндлами принуждает его
            // НЕ наследовать их — и stdout/stdin идут в псевдоконсоль.
            var si = new STARTUPINFOEX
            {
                cb = Marshal.SizeOf<STARTUPINFOEX>(),
                dwFlags = STARTF_USESTDHANDLES,
                lpAttributeList = attrList
            };
            if (!CreateProcessW(
                    null, commandLine, IntPtr.Zero, IntPtr.Zero,
                    bInheritHandles: false, EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, workingDir,
                    ref si, out pi))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessW: {commandLine}");
            }
            started = true;

            // Стороны пайпов, отданные PTY (inR, outW), родителю больше не нужны.
            CloseHandle(inR);
            CloseHandle(outW);

            var log = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.Read);
            var ptyProcess = new PtyProcess(pty, inW, outR, pi.hProcess, pi.dwProcessId, logPath, log);
            ptyProcess._reader = Task.Run(ptyProcess.ReaderLoop);
            CloseHandle(pi.hThread);
            return ptyProcess;
        }
        catch
        {
            // Не стартовали (атрибуты / CreateProcessW): освободить все хэндлы и псевдоконсоль,
            // иначе пайпы и PTY утекают до конца процесса. Стартовали, но обвязка упала
            // (FileStream и т.п.): погасить процесс и освободить свои стороны пайпов.
            if (!started)
            {
                CloseHandle(inR);
                CloseHandle(inW);
                CloseHandle(outR);
                CloseHandle(outW);
                ClosePseudoConsole(pty);
            }
            else
            {
                CloseHandle(inW);
                CloseHandle(outR);
                ClosePseudoConsole(pty);
                try { Process.GetProcessById(pi.dwProcessId).Kill(true); } catch { /* уже ушёл */ }
            }
            throw;
        }
        finally
        {
            DeleteProcThreadAttributeList(attrList);
            Marshal.FreeHGlobal(attrList);
        }
    }

    /// <summary>Экран → лог (блокирующий ReadFile на фоновом потоке; конец — EOF после ClosePseudoConsole).</summary>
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

    /// <summary>Напечатать в терминал процесса (ввод PTY). Байты — UTF-8 (см. класс).</summary>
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
        // ClosePseudoConsole завершает дерево дочерних процессов и PTY; в outR может прийти
        // финальный кадр — reader должен его дренировать, поэтому закрываем outR ПОСЛЕ reader.
        try
        {
            ClosePseudoConsole(_pty);
        }
        catch
        {
            // уже закрыта
        }
        try
        {
            CloseHandle(_inputWrite); // разблокировать висящий Send
        }
        catch
        {
        }
        try
        {
            _reader?.Wait(2000); // дать reader дренировать вывод до EOF
        }
        catch
        {
        }
        try
        {
            CloseHandle(_outputRead);
        }
        catch
        {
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
            // лог уже закрыт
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
