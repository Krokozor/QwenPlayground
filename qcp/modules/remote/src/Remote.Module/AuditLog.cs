using System.Text;

namespace Remote.Module;

/// <summary>
/// Append-only audit log of every tool call the agent makes on this machine (R3 "сквозняк").
/// The owner's requirement: "remote должен логировать твои действия" — and the future WebUI
/// (R5) will read this file to show what happened.
///
/// Design rules:
///   - Auditing must NEVER break a tool call: every write is wrapped in try/catch and swallows
///     failures (a full disk or a locked file must not turn a successful action into an error).
///   - One line per event, ISO-8601 timestamp, pipe-separated fields.
///   - Per-user stable location: %LOCALAPPDATA%\RemoteQcp\audit.log (created on first write).
/// </summary>
public static class AuditLog
{
    private static readonly object WriteLock = new();
    private static readonly string LogDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteQcp");
    private static readonly string LogPath = System.IO.Path.Combine(LogDir, "audit.log");

    /// <summary>Absolute path of the audit log (for the future WebUI / diagnostics).</summary>
    public static string LogFilePath => LogPath;

    /// <summary>Log a tool request: timestamp, tool name, and the raw argument JSON (truncated).</summary>
    public static void LogRequest(string tool, string argsJson) =>
        Write("request", tool, Truncate(argsJson, 500));

    /// <summary>Log a tool error (exception message).</summary>
    public static void LogError(string tool, string error) =>
        Write("error", tool, Truncate(error, 500));

    /// <summary>Log a gate event (R6a): server activation/deactivation, connection, rejection.</summary>
    public static void LogGate(string detail) =>
        Write("gate", "gate", Truncate(detail, 300));

    private static void Write(string kind, string tool, string detail)
    {
        try
        {
            Directory.CreateDirectory(LogDir);
            var line = $"{DateTime.Now:O} | {kind,-7} | {tool,-14} | {detail}{Environment.NewLine}";
            lock (WriteLock)
            {
                File.AppendAllText(LogPath, line, Encoding.UTF8);
            }
        }
        catch
        {
            // Auditing is best-effort: never let it break the tool call.
        }
    }

    private static string Truncate(string s, int max) =>
        string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max] + "…";
}