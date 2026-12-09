using System.Diagnostics;
using System.Text;

namespace Remote.Module;

/// <summary>
/// PTY session manager for the remote module (R4): tracks ConPTY processes the agent starts and
/// provides the pty_start / pty_send / pty_read / pty_stop / pty_list semantics.
///
/// Mirrors the harness's Console shelf (DetachManager) but self-contained: no session dir, no
/// processes.json, no exit notifications — just an in-memory dictionary of live sessions. The
/// owner confirmed one agent drives the remote at a time, so a simple lock-guarded dictionary is
/// enough (no multi-writer model).
///
/// Output lives in per-session log files under %LOCALAPPDATA%\RemoteQcp\pty_&lt;guid&gt;.log; the
/// full history stays readable via the remote read_file tool, while pty_read returns only the
/// NEW bytes since the last read (per-session cursor) — a self-delimiting REPL loop.
/// </summary>
public static class PtySessions
{
    private sealed class Session
    {
        public required PtyProcess Pty { get; init; }
        public required string Command { get; init; }
        public DateTime StartedAt { get; } = DateTime.Now;
        public long ReadOffset { get; set; }
    }

    private static readonly Dictionary<int, Session> _sessions = new();
    private static readonly object _gate = new();

    /// <summary>
    /// Periodic cleanup of exited sessions (bughunt iter-2 L4): without it, a session that
    /// exits naturally keeps its PtyProcess (blocked reader thread + open handles) until the
    /// next pty_start/pty_list. The timer sweeps every 10 s; disposal happens OUTSIDE the lock
    /// (PtyProcess.Dispose waits up to 2 s for its reader).
    /// </summary>
    private static readonly System.Threading.Timer CleanupTimer = new(
        _ => CleanupExited(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));

    /// <summary>Number of live PTY sessions (for the WebUI status panel).</summary>
    public static int Count
    {
        get { lock (_gate) return _sessions.Count; }
    }

    /// <summary>Log directory: %LOCALAPPDATA%\RemoteQcp\ (created on first use).</summary>
    private static string LogDir
    {
        get
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteQcp");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>Start a command on a pseudo-console; returns (pid, logPath).</summary>
    public static (int Pid, string LogPath) Start(string commandLine, string? workingDir)
    {
        var logPath = System.IO.Path.Combine(LogDir, $"pty_{Guid.NewGuid():N}.log");
        var pty = PtyProcess.Start(commandLine, workingDir ?? Environment.CurrentDirectory, logPath);
        CleanupExited(); // bug M3: drop exited sessions before adding a new one
        lock (_gate)
        {
            _sessions[pty.Pid] = new Session { Pty = pty, Command = commandLine };
        }
        return (pty.Pid, logPath);
    }

    /// <summary>Type bytes into a session's terminal (UTF-8; see PtyProcess).</summary>
    public static string Send(int pid, byte[] bytes)
    {
        Session? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(pid, out session))
                return $"Error: pid {pid} is not a remote PTY session (use pty_list to see live sessions).";
        }
        try
        {
            session.Pty.Send(bytes);
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            return $"Error: failed to write to pid {pid}: {e.Message}";
        }
        return $"sent {bytes.Length} bytes to pid {pid}";
    }

    /// <summary>
    /// Read NEW output from a session (everything since the last pty_read — per-session cursor).
    /// Returns "(no new output)" when there is nothing new. Capped at maxBytes per call.
    /// The read never splits a multi-byte UTF-8 character (bug M4): an incomplete trailing
    /// sequence is kept for the next read instead of being decoded as replacement garbage.
    /// </summary>
    public static string ReadSince(int pid, int maxBytes)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(pid, out var session))
                return $"Error: pid {pid} is not a remote PTY session (use pty_list to see live sessions).";

            var logPath = session.Pty.LogPath;
            if (!File.Exists(logPath))
                return "(no output yet)";
            try
            {
                var fi = new FileInfo(logPath);
                if (fi.Length < session.ReadOffset)
                    session.ReadOffset = 0; // file was recreated (shouldn't happen, but be honest)
                var available = fi.Length - session.ReadOffset;
                if (available <= 0)
                    return "(no new output)";
                var toRead = (int)Math.Min(available, maxBytes);
                byte[] buffer;
                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Seek(session.ReadOffset, SeekOrigin.Begin);
                    buffer = new byte[toRead];
                    var read = fs.Read(buffer, 0, toRead);
                    // Don't cut a UTF-8 character in half: decode only up to the last complete
                    // character and leave the trailing partial sequence for the next read.
                    int safe = TrimToUtf8Boundary(buffer, read);
                    session.ReadOffset += safe;
                    return Encoding.UTF8.GetString(buffer, 0, safe);
                }
            }
            catch (IOException)
            {
                return "(no new output)";
            }
        }
    }

    /// <summary>
    /// Length of a buffer prefix that ends on a UTF-8 character boundary: if the tail holds an
    /// incomplete multi-byte sequence, its bytes are excluded (the caller keeps them for the next
    /// read). Pure function — unit tested.
    /// </summary>
    internal static int TrimToUtf8Boundary(byte[] buffer, int len)
    {
        if (len <= 0) return 0;
        // Walk back over continuation bytes (10xxxxxx) to find the lead byte of the last char.
        int i = len - 1;
        int back = 0;
        while (i >= 0 && back < 3 && (buffer[i] & 0xC0) == 0x80)
        {
            i--;
            back++;
        }
        if (i < 0) return 0; // only continuation bytes — nothing decodable
        byte lead = buffer[i];
        // Lead-byte class → expected sequence length. (The old `lead < 0xC0 → -1` branch was
        // unreachable: after the continuation walk, buffer[i] is either ASCII (<0x80) or a
        // real lead (>=0xC0) — bughunt iter-2 L13.)
        int expected = lead < 0x80 ? 1 : lead < 0xE0 ? 2 : lead < 0xF0 ? 3 : 4;
        int available = len - i;    // lead + continuations present
        return available >= expected ? len : i; // complete char → keep all; incomplete → drop it
    }

    /// <summary>
    /// Stop a session: kill the process tree (best effort — the pseudo-console close alone does
    /// NOT terminate children, which the old pty_stop description wrongly promised), then close
    /// the pseudo-console.
    /// </summary>
    public static string Stop(int pid)
    {
        Session? session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(pid, out session))
                return $"Error: pid {pid} is not a remote PTY session.";
            _sessions.Remove(pid);
        }
        try
        {
            using var proc = Process.GetProcessById(pid);
            if (!proc.HasExited) proc.Kill(entireProcessTree: true);
        }
        catch { /* already gone / not ours — best effort */ }
        try { session.Pty.Dispose(); } catch { /* best effort */ }
        return $"stopped pid {pid} (process tree killed, pseudo-console closed).";
    }

    /// <summary>List live (and recently-exited) sessions with pid, state, age, command and log path.</summary>
    public static string List()
    {
        CleanupExited(); // bug M3: exited sessions don't accumulate forever
        List<string> lines;
        lock (_gate)
        {
            lines = _sessions.Select(kv =>
            {
                var s = kv.Value;
                bool alive;
                try { alive = !Process.GetProcessById(kv.Key).HasExited; }
                catch { alive = false; }
                var age = (DateTime.Now - s.StartedAt).TotalSeconds;
                return $"pid {kv.Key}: {(alive ? "running" : "exited")} {age:N0}s — {Truncate(s.Command, 80)} (log: {s.Pty.LogPath})";
            }).ToList();
        }
        if (lines.Count == 0)
            return "no remote PTY sessions";
        return $"{lines.Count} session(s):\n" + string.Join("\n", lines);
    }

    /// <summary>
    /// Drop sessions whose process has exited and dispose their PTYs. Removal happens under
    /// the lock; disposal OUTSIDE it (PtyProcess.Dispose waits up to 2 s for its reader —
    /// holding the lock that long would block every pty tool). Also run periodically by
    /// <see cref="CleanupTimer"/> (bughunt iter-2 L4).
    /// </summary>
    private static void CleanupExited()
    {
        List<Session> dead = [];
        lock (_gate)
        {
            foreach (var kv in _sessions)
            {
                try
                {
                    using var proc = Process.GetProcessById(kv.Key);
                    if (proc.HasExited) dead.Add(kv.Value);
                }
                catch
                {
                    dead.Add(kv.Value); // process gone — the handle is dead too
                }
            }
            foreach (var s in dead) _sessions.Remove(s.Pty.Pid, out _);
        }
        foreach (var s in dead)
        {
            try { s.Pty.Dispose(); } catch { /* best effort */ }
        }
        CleanupOldLogs();
    }

    /// <summary>
    /// Delete pty log files older than <see cref="Limits.PtyLogRetentionDays"/> (by
    /// LastWriteTime) — bounds disk usage on long-running modules (bughunt iter-3 M2). Logs of
    /// sessions still in the dictionary are NEVER touched (an idle session's log can be old
    /// even though the session is alive). Best effort.
    /// </summary>
    private static void CleanupOldLogs()
    {
        try
        {
            var dir = LogDir;
            var cutoff = DateTime.Now.AddDays(-Limits.PtyLogRetentionDays);
            HashSet<string> liveLogs;
            lock (_gate)
            {
                liveLogs = new HashSet<string>(_sessions.Values.Select(s => s.Pty.LogPath), StringComparer.OrdinalIgnoreCase);
            }
            foreach (var file in Directory.EnumerateFiles(dir, "pty_*.log"))
            {
                if (liveLogs.Contains(file)) continue;
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff) File.Delete(file);
                }
                catch { /* best effort */ }
            }
        }
        catch { /* best effort */ }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}