using System.Text.Json;

namespace Remote.Module;

/// <summary>
/// Persistent module settings (R6a): %LOCALAPPDATA%\RemoteQcp\config.json.
///
/// Currently holds the QCP gate token saved from the WebUI ("запомнить токен"). The owner's
/// decision: tokens live on the MODULE side, never in the browser (browser cache is not a
/// safe store). The <c>--token</c> CLI flag takes precedence over the saved value for the
/// current run, but does NOT overwrite the saved config.
///
/// Best-effort like AuditLog: a corrupt/unwritable file must never stop the module.
/// </summary>
public sealed class ModuleConfig
{
    /// <summary>The saved gate token (null/empty = no token, free entry).</summary>
    public string? Token { get; set; }

    private static readonly string ConfigDir = System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemoteQcp");
    private static readonly string ConfigPath = System.IO.Path.Combine(ConfigDir, "config.json");

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Absolute path of the config file (for diagnostics / WebUI status).</summary>
    public static string ConfigFilePath => ConfigPath;

    /// <summary>Load the config; a missing or corrupt file yields an empty config.</summary>
    public static ModuleConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var loaded = JsonSerializer.Deserialize<ModuleConfig>(File.ReadAllText(ConfigPath), Options);
                if (loaded is not null) return loaded;
            }
        }
        catch (Exception ex)
        {
            // Corrupt config: fall back to empty (free entry) rather than die — but SAY so
            // (bughunt iter-2 L2): a SILENT downgrade to free entry is a security surprise the
            // owner should see in the log.
            Console.Error.WriteLine(
                $"[remote] WARNING: config.json is corrupt or unreadable ({ex.Message}) — " +
                $"falling back to an EMPTY config (free entry). File: {ConfigPath}");
        }
        return new ModuleConfig();
    }

    /// <summary>Persist the config (best-effort; failures are swallowed like AuditLog).</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            // Atomic write (bughunt iter-2 L2): temp file + replace, so a crash mid-write
            // can't corrupt the config — corruption used to mean a silent free-entry gate.
            var tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[remote] WARNING: failed to save config: {ex.Message}");
        }
    }
}