using System.Text;
using System.Text.RegularExpressions;

namespace Remote.Module;

/// <summary>
/// File operations for the remote module (R2): read/write/list/grep/glob on the remote
/// machine's filesystem. Pure logic (no QCP protocol here) — RemoteModule parses the request
/// payload, calls these, and sends the response. Kept separate so the logic is testable and
/// the protocol layer stays thin.
///
/// Limits guard against runaway output: read_file max_bytes, grep max_results, list_dir /
/// glob entry caps. Paths are resolved against the process working directory (or absolute).
/// </summary>
public static class FileOps
{
    // Canonical values live in Limits (single place); these public consts stay as the
    // FileOps-local API (tests and callers reference them).
    public const int DefaultReadMaxBytes = Limits.ReadDefaultMaxBytes;
    public const int DefaultGrepMaxResults = Limits.GrepDefaultMaxResults;
    public const int MaxListEntries = Limits.ListMaxEntries;
    public const int MaxGlobResults = Limits.GlobMaxResults;

    // ── read_file ─────────────────────────────────────────────────────────────────────

    /// <summary>Reads a text file. Returns its content, or an error / binary notice.</summary>
    public static string ReadFile(string path, int maxBytes)
    {
        if (maxBytes <= 0) maxBytes = DefaultReadMaxBytes;
        // Hard cap on the PARAMETER (bughunt iter-3 M1): an uncapped max_bytes lets the agent
        // read a huge file into one response — the JSON frame could exceed the shared frame cap
        // (64 MB) and the harness would kill the connection. get_file is the tool for large files.
        if (maxBytes > Limits.ReadMaxAllowedBytes)
            return $"Error: max_bytes exceeds the allowed cap ({Limits.ReadMaxAllowedBytes} bytes). Use get_file for large files.";
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return $"Error: invalid path '{path}': {ex.Message}"; }

        if (!File.Exists(full))
            return $"Error: file not found: {path}";

        var info = new FileInfo(full);
        if (info.Length > maxBytes)
            return $"Error: file too large ({info.Length} bytes > {maxBytes} limit). " +
                   $"Raise max_bytes or read it in pieces (offset/limit tooling is a later phase).";

        try
        {
            var bytes = File.ReadAllBytes(full);
            // Binary heuristic: a NUL byte in the content almost certainly means binary.
            if (bytes.AsSpan(0, Math.Min(bytes.Length, Limits.ReadBinaryProbeBytes)).IndexOf((byte)0) >= 0)
                return $"[binary file: {path}, {info.Length} bytes — not shown as text]";
            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex)
        {
            return $"Error reading {path}: {ex.Message}";
        }
    }

    // ── write_file ────────────────────────────────────────────────────────────────────

    /// <summary>Writes content to a file (create/overwrite or append). Creates parent dirs.</summary>
    public static string WriteFile(string path, string content, bool append)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return $"Error: invalid path '{path}': {ex.Message}"; }

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (append) File.AppendAllText(full, content);
            else File.WriteAllText(full, content);
            var info = new FileInfo(full);
            return $"Wrote {info.Length} bytes to {full} ({(append ? "appended" : "created/overwritten")}).";
        }
        catch (Exception ex)
        {
            return $"Error writing {path}: {ex.Message}";
        }
    }

    /// <summary>Writes binary bytes to a file (create/overwrite or append). Creates parent dirs. Used by put_file (R7).</summary>
    public static string WriteFileBytes(string path, byte[] data, bool append)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return $"Error: invalid path '{path}': {ex.Message}"; }

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(full, append ? FileMode.Append : FileMode.Create, FileAccess.Write))
                fs.Write(data, 0, data.Length);
            var info = new FileInfo(full);
            return $"Wrote {info.Length} bytes to {full} ({(append ? "appended" : "created/overwritten")}).";
        }
        catch (Exception ex)
        {
            return $"Error writing {path}: {ex.Message}";
        }
    }

    // ── list_dir ──────────────────────────────────────────────────────────────────────

    /// <summary>Lists a directory: subdirectories + files with sizes. Capped at MaxListEntries.</summary>
    public static string ListDir(string path)
    {
        string full;
        try { full = Path.GetFullPath(string.IsNullOrEmpty(path) ? "." : path); }
        catch (Exception ex) { return $"Error: invalid path '{path}': {ex.Message}"; }

        if (!Directory.Exists(full))
            return $"Error: directory not found: {path}";

        try
        {
            var di = new DirectoryInfo(full);
            var sb = new StringBuilder();
            sb.AppendLine($"Directory: {di.FullName}");

            int shown = 0;
            foreach (var d in di.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (shown >= MaxListEntries) { sb.AppendLine($"  … (truncated at {MaxListEntries} entries)"); return sb.ToString(); }
                sb.AppendLine($"  [dir]  {d.Name}/");
                shown++;
            }
            foreach (var f in di.EnumerateFiles().OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (shown >= MaxListEntries) { sb.AppendLine($"  … (truncated at {MaxListEntries} entries)"); return sb.ToString(); }
                sb.AppendLine($"  [file] {f.Name}  ({f.Length} bytes)");
                shown++;
            }

            int dirCount = 0, fileCount = 0;
            // Count to the END (bughunt iter-2 L14): the old loop broke at MaxListEntries and
            // printed a lying "Total: 501 dirs" for a 5000-entry directory. The display loops
            // above already enumerate everything (OrderBy forces it), so this adds no new cost.
            foreach (var _ in di.EnumerateDirectories()) dirCount++;
            foreach (var _ in di.EnumerateFiles()) fileCount++;
            sb.AppendLine($"Total: {dirCount} dirs, {fileCount} files");
            return sb.ToString();
        }
        catch (Exception ex)
        {
            return $"Error listing {path}: {ex.Message}";
        }
    }

    // ── grep ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Searches files under <paramref name="path"/> for a regex pattern. Returns
    /// "path:line: content" matches. Skips binary files (NUL heuristic). Optional glob filter
    /// on file names. Capped at maxResults.
    /// </summary>
    public static string Grep(string pattern, string path, string? globFilter, bool ignoreCase, int maxResults)
    {
        if (maxResults <= 0) maxResults = DefaultGrepMaxResults;
        // Hard cap on the PARAMETER (bughunt iter-3 M5): an uncapped max_results lets a broad
        // pattern produce a response larger than the shared frame cap (the harness would kill
        // the connection). The TOTAL time budget below is the companion guard.
        if (maxResults > Limits.GrepMaxResultsAllowed)
            return $"Error: max_results exceeds the allowed cap ({Limits.GrepMaxResultsAllowed}). Narrow the pattern or path.";

        Regex regex;
        try
        {
            // Match timeout (bughunt iter-2 H2): a pathological pattern ((a+)+$) would
            // otherwise backtrack forever — requests are sequential per connection, so one
            // bad regex would hang the WHOLE channel. On timeout the search aborts with a
            // clear error instead of spinning.
            regex = new Regex(pattern,
                ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None,
                TimeSpan.FromSeconds(Limits.GrepMatchTimeoutSec));
        }
        catch (ArgumentException ex)
        {
            return $"Error: invalid regex pattern: {ex.Message}";
        }

        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { return $"Error: invalid path '{path}': {ex.Message}"; }

        var results = new List<string>();
        // TOTAL search budget (bughunt iter-3 M5): GrepMatchTimeoutSec bounds each IsMatch
        // call, but a pattern costing ~4.9 s per line over thousands of lines would still spin
        // for hours while blocking the connection's request queue. This bounds the whole search.
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var totalBudget = TimeSpan.FromSeconds(Limits.GrepTotalTimeoutSec);
        try
        {
            foreach (var file in EnumerateFiles(full, globFilter))
            {
                if (results.Count >= maxResults) break;
                if (stopwatch.Elapsed >= totalBudget)
                    return $"Error: search exceeded the total time budget ({Limits.GrepTotalTimeoutSec}s) — narrow the pattern or path.";
                try
                {
                    // Skip binary files (NUL in the first chunk).
                    using var fs = File.OpenRead(file);
                    var buf = new byte[Math.Min(Limits.GrepBinaryProbeBytes, fs.Length)];
                    int rd = fs.Read(buf, 0, buf.Length);
                    if (rd > 0 && buf.AsSpan(0, rd).IndexOf((byte)0) >= 0) continue;
                    fs.Seek(0, SeekOrigin.Begin);

                    using var reader = new StreamReader(fs);
                    int lineNo = 0;
                    while (true)
                    {
                        // Capped line read (bughunt iter-2 L5): a 100 MB single-line file must
                        // not become a 100 MB string. Overlong lines are truncated for matching
                        // and the rest of the line is consumed and discarded.
                        string? line = ReadLineCapped(reader, Limits.GrepMaxLineChars, out bool lineTruncated);
                        if (line is null) break;
                        lineNo++;
                        // Amortized total-budget check (every 1024 lines — a stopwatch read per
                        // line would be cheap, but the regex work dwarfs it anyway).
                        if ((lineNo & 1023) == 0 && stopwatch.Elapsed >= totalBudget)
                            return $"Error: search exceeded the total time budget ({Limits.GrepTotalTimeoutSec}s) — narrow the pattern or path.";
                        if (regex.IsMatch(line))
                        {
                            results.Add($"{file}:{lineNo}: {Truncate(line.Trim(), Limits.GrepLineTruncateChars)}" +
                                        (lineTruncated ? " [line truncated]" : ""));
                            if (results.Count >= maxResults) break;
                        }
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // The pattern is pathological for this content — abort the whole search
                    // (every further file would time out the same way). H2.
                    return $"Error: regex timed out after {Limits.GrepMatchTimeoutSec}s on '{file}' " +
                           "(the pattern is likely pathological, e.g. nested quantifiers — simplify it).";
                }
                catch
                {
                    // Unreadable file — skip it, keep searching.
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // The glob FILTER pattern is pathological (it is matched inside the enumerator) —
            // bughunt iter-3 H2 extended the grep timeout to the glob filter as well.
            return $"Error: glob filter pattern timed out after {Limits.GlobMatchTimeoutSec}s " +
                   "(the pattern is likely pathological — simplify it).";
        }
        catch (Exception ex)
        {
            return $"Error searching {path}: {ex.Message}";
        }

        if (results.Count == 0)
            return "No matches.";

        var sb = new StringBuilder();
        sb.AppendLine($"{results.Count} match(es):");
        foreach (var r in results) sb.AppendLine(r);
        if (results.Count >= maxResults)
            sb.AppendLine($"(truncated at {maxResults} results — narrow the pattern or path)");
        return sb.ToString();
    }

    // ── glob ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Finds files matching a glob pattern under <paramref name="basePath"/> (default: CWD).
    /// Supports *, ** and ?. Returns matching paths (relative to basePath for readability).
    /// </summary>
    public static string Glob(string pattern, string? basePath)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "Error: empty glob pattern.";

        string root;
        try { root = Path.GetFullPath(string.IsNullOrEmpty(basePath) ? "." : basePath); }
        catch (Exception ex) { return $"Error: invalid base path: {ex.Message}"; }

        if (!Directory.Exists(root))
            return $"Error: base directory not found: {basePath}";

        GlobMatcher matcher;
        try { matcher = new GlobMatcher(pattern); }
        catch (Exception ex) { return $"Error: invalid glob pattern: {ex.Message}"; }

        var results = new List<string>();
        try
        {
            foreach (var file in EnumerateFilesSafe(root))
            {
                var rel = Path.GetRelativePath(root, file);
                if (matcher.Match(rel))
                {
                    results.Add(rel.Replace('\\', '/'));
                    if (results.Count >= MaxGlobResults) break;
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Bughunt iter-3 H2: the glob pattern is user input and its regex now has a
            // match timeout — a pathological pattern aborts with a clear error instead of
            // spinning forever (requests are sequential per connection).
            return $"Error: glob pattern timed out after {Limits.GlobMatchTimeoutSec}s on a path " +
                   "(the pattern is likely pathological, e.g. repeated '*a' — simplify it).";
        }
        catch (Exception ex)
        {
            return $"Error searching {root}: {ex.Message}";
        }

        if (results.Count == 0)
            return $"No files matched '{pattern}' under {root}.";

        results.Sort(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.AppendLine($"{results.Count} file(s) matching '{pattern}' under {root}:");
        foreach (var r in results) sb.AppendLine(r);
        if (results.Count >= MaxGlobResults)
            sb.AppendLine($"(truncated at {MaxGlobResults} results)");
        return sb.ToString();
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────

    /// <summary>Enumerates files under a path (file → itself; dir → recursive). Glob filter on relative name.</summary>
    private static IEnumerable<string> EnumerateFiles(string path, string? globFilter)
    {
        if (File.Exists(path))
        {
            yield return path;
            yield break;
        }
        if (!Directory.Exists(path))
            yield break;

        GlobMatcher? filter = null;
        if (!string.IsNullOrEmpty(globFilter))
        {
            try { filter = new GlobMatcher(globFilter); }
            catch { filter = null; }
        }

        foreach (var file in EnumerateFilesSafe(path))
        {
            if (filter != null)
            {
                var rel = Path.GetRelativePath(path, file);
                if (!filter.Match(rel)) continue;
            }
            yield return file;
        }
    }

    /// <summary>
    /// Recursive file enumeration that survives bad directories (bug M6): one inaccessible or
    /// vanishing folder used to throw UnauthorizedAccessException/DirectoryNotFoundException and
    /// abort the whole search with zero results. Inaccessible dirs are skipped, reparse points
    /// (symlinks/junctions) are not followed (no loops), and a dir vanishing mid-walk is skipped.
    /// </summary>
    internal static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            var subdirs = new List<string>();
            var files = new List<string>();
            try
            {
                foreach (var sd in Directory.EnumerateDirectories(dir))
                {
                    try
                    {
                        var attr = File.GetAttributes(sd);
                        if ((attr & FileAttributes.ReparsePoint) != 0) continue; // don't follow links
                    }
                    catch { /* vanished — still try to push, the walk below skips it */ }
                    subdirs.Add(sd);
                }
            }
            catch { /* dir unreadable — skip it, keep walking */ }

            try
            {
                files.AddRange(Directory.EnumerateFiles(dir));
            }
            catch { /* dir unreadable/vanished — skip */ }

            foreach (var f in files) yield return f;

            foreach (var sd in subdirs) stack.Push(sd);
        }
    }

    /// <summary>
    /// Matches file paths against a glob pattern. Supports <c>*</c> (within a segment),
    /// <c>**</c> / <c>**/</c> (across segments), <c>?</c> (one char).
    ///
    /// Follows the ripgrep/git convention: a pattern <b>without</b> separators (e.g. <c>*.cs</c>)
    /// matches the file <b>name</b> at any depth; a pattern <b>with</b> separators
    /// (e.g. <c>src/*.cs</c>, <c>**/*.cs</c>) matches the full relative path. This is what makes
    /// <c>grep --glob *.cs</c> find .cs files in subdirectories, as users expect.
    /// </summary>
    public sealed class GlobMatcher
    {
        private readonly Regex _regex;
        private readonly bool _matchFileNameOnly;

        public GlobMatcher(string pattern)
            : this(pattern, TimeSpan.FromSeconds(Limits.GlobMatchTimeoutSec))
        {
        }

        /// <summary>Test seam: custom match timeout (production uses Limits.GlobMatchTimeoutSec).</summary>
        internal GlobMatcher(string pattern, TimeSpan matchTimeout)
        {
            var normalized = pattern.Replace('\\', '/').TrimStart('/');
            _matchFileNameOnly = !normalized.Contains('/');
            _regex = BuildRegex(normalized, matchTimeout);
        }

        /// <summary>Matches a path relative to the search root (either '/' or '\\' separators).</summary>
        public bool Match(string relativePath)
        {
            var normalizedPath = relativePath.Replace('\\', '/');
            if (_matchFileNameOnly)
            {
                int slash = normalizedPath.LastIndexOf('/');
                string fileName = slash >= 0 ? normalizedPath[(slash + 1)..] : normalizedPath;
                return _regex.IsMatch(fileName);
            }
            return _regex.IsMatch(normalizedPath);
        }

        private static Regex BuildRegex(string pattern, TimeSpan matchTimeout)
        {
            var sb = new StringBuilder("^");
            for (int i = 0; i < pattern.Length; i++)
            {
                char c = pattern[i];
                if (c == '*')
                {
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                    {
                        i++; // consume the second '*'
                        if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                        {
                            sb.Append("(?:.*/)?"); // **/ = zero or more segments
                            i++;                   // consume the '/'
                        }
                        else
                        {
                            sb.Append(".*");       // trailing ** = anything
                        }
                    }
                    else
                    {
                        sb.Append("[^/]*");        // * = within a segment
                    }
                }
                else if (c == '?')
                {
                    sb.Append("[^/]");
                }
                else
                {
                    sb.Append(Regex.Escape(c.ToString()));
                }
            }
            sb.Append('$');
            // Match timeout (bughunt iter-3 H2): glob patterns are user input, and a
            // pathological one (*a*a*a*…x) backtracks catastrophically over long paths —
            // the same family grep got a timeout for in iter-2 H2. Confirmed empirically:
            // >150 s without a timeout on a 24-pair pattern.
            return new Regex(sb.ToString(), RegexOptions.IgnoreCase, matchTimeout);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    /// <summary>
    /// Reads one line with a hard char cap (bughunt iter-2 L5). If the line exceeds the cap,
    /// its remainder is consumed and discarded and the truncated prefix is returned with
    /// <paramref name="lineTruncated"/> = true. Returns null at EOF with no content.
    /// </summary>
    internal static string? ReadLineCapped(TextReader reader, int maxChars, out bool lineTruncated)
    {
        lineTruncated = false;
        var sb = new StringBuilder();
        int c;
        while ((c = reader.Read()) >= 0)
        {
            if (c == '\n') break;
            if (sb.Length < maxChars)
            {
                if (c != '\r') sb.Append((char)c);
            }
            else
            {
                // Over the cap: consume the rest of the line (discard) and mark truncated.
                lineTruncated = true;
                while ((c = reader.Read()) >= 0 && c != '\n') { /* discard */ }
                break;
            }
        }
        if (c < 0 && sb.Length == 0 && !lineTruncated) return null; // EOF, nothing read
        return sb.ToString();
    }
}
