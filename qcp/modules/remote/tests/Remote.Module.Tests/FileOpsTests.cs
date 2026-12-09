using Xunit;
namespace Remote.Module.Tests;

/// <summary>
/// FileOps over a real temp tree: glob/grep/list_dir behaviour and the M6 robust enumeration.
/// </summary>
public class FileOpsTests : IDisposable
{
    private readonly string _root;

    public FileOpsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "remote_module_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Write("a.cs", "class Foo {}\n");
        Write(Path.Combine("sub", "b.cs"), "class Bar {}\n");
        Write(Path.Combine("sub", "deep", "c.txt"), "hello Foo world\n");
        Write(Path.Combine("src", "d.cs"), "nothing here\n");
    }

    private void Write(string relPath, string content)
    {
        var full = Path.Combine(_root, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void GlobNameOnlyFindsFilesAtAnyDepth()
    {
        var result = FileOps.Glob("*.cs", _root);
        Assert.Contains("3 file(s)", result);
        Assert.Contains("a.cs", result);
        Assert.Contains("sub/b.cs", result);
        Assert.Contains("src/d.cs", result);
        Assert.DoesNotContain("c.txt", result);
    }

    [Fact]
    public void GlobPathPatternMatchesFullPath()
    {
        var result = FileOps.Glob("src/*.cs", _root);
        Assert.Contains("1 file(s)", result);
        Assert.Contains("src/d.cs", result);
    }

    [Fact]
    public void GlobDoubleStarCrossesSegments()
    {
        var result = FileOps.Glob("sub/**/*.cs", _root);
        Assert.Contains("sub/b.cs", result);
    }

    [Fact]
    public void GrepFindsPathLineContent()
    {
        var result = FileOps.Grep("Foo", _root, null, false, 100);
        Assert.Contains("2 match(es)", result);
        Assert.Contains("a.cs:1: class Foo {}", result.Replace('\\', '/'));
        Assert.Contains("c.txt:1: hello Foo world", result.Replace('\\', '/'));
    }

    [Fact]
    public void GrepWithGlobFilter()
    {
        var result = FileOps.Grep("class", _root, "*.cs", false, 100);
        Assert.Contains("2 match(es)", result);
        Assert.DoesNotContain("c.txt", result);
    }

    [Fact]
    public void GrepMaxResultsCaps()
    {
        var result = FileOps.Grep("class", _root, null, false, 1);
        Assert.Contains("1 match(es)", result);
        Assert.Contains("truncated at 1 results", result);
    }

    [Fact]
    public void ReadFileReturnsContentAndDetectsBinary()
    {
        Assert.Contains("class Foo", FileOps.ReadFile(Path.Combine(_root, "a.cs"), 1000));
        var bin = Path.Combine(_root, "blob.bin");
        File.WriteAllBytes(bin, [1, 2, 0, 3]);
        Assert.Contains("[binary file", FileOps.ReadFile(bin, 1000));
    }

    [Fact]
    public void ListDirShowsDirsAndFiles()
    {
        var result = FileOps.ListDir(_root);
        Assert.Contains("[dir]  sub/", result);
        Assert.Contains("[file] a.cs", result);
        Assert.Contains("Total:", result);
    }

    [Fact]
    public void EnumerateFilesSafeWalksTheWholeTree()
    {
        var files = FileOps.EnumerateFilesSafe(_root).Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).ToList();
        Assert.Contains("a.cs", files);
        Assert.Contains("sub/b.cs", files);
        Assert.Contains("sub/deep/c.txt", files);
        Assert.Contains("src/d.cs", files);
        Assert.Equal(4, files.Count);
    }

    [Fact]
    public void GrepOnInaccessiblePathDoesNotThrow()
    {
        // M6: a missing path yields "No matches" instead of an exception escaping the tool.
        var result = FileOps.Grep("x", Path.Combine(_root, "does_not_exist"), null, false, 10);
        Assert.Equal("No matches.", result);
    }

    [Fact]
    public void GrepTruncatesOverlongLines()
    {
        // L5: a single-line file bigger than GrepMaxLineChars must not become a giant string —
        // the line is truncated for matching and marked.
        var big = Path.Combine(_root, "big.txt");
        File.WriteAllText(big, "needle" + new string('x', Limits.GrepMaxLineChars + 500_000)); // one line, no newline
        var result = FileOps.Grep("needle", big, null, false, 10);
        Assert.Contains("1 match(es)", result);
        Assert.Contains("[line truncated]", result);
    }

    [Theory]
    [InlineData("hello\nworld\n", 2)]            // plain lines
    [InlineData("a\r\nb\r\n", 2)]                // CRLF collapses
    [InlineData("", 0)]                          // empty file → no lines
    [InlineData("no-newline-end", 1)]            // EOF without trailing newline still yields the line
    public void ReadLineCappedPlainLines(string content, int expectedLines)
    {
        using var reader = new StringReader(content);
        int count = 0;
        while (FileOps.ReadLineCapped(reader, 1_000_000, out _) is not null) count++;
        Assert.Equal(expectedLines, count);
    }

    [Fact]
    public void ReadLineCappedTruncatesAndConsumesTheRest()
    {
        // One overlong line followed by a normal line: the first is truncated + fully consumed,
        // the second arrives intact (the reader is NOT left mid-line).
        var overlong = new string('y', 50);
        var content = overlong + "\nsecond\n";
        using var reader = new StringReader(content);
        var first = FileOps.ReadLineCapped(reader, 10, out bool truncated);
        Assert.Equal(new string('y', 10), first);
        Assert.True(truncated);
        var second = FileOps.ReadLineCapped(reader, 10, out truncated);
        Assert.Equal("second", second);
        Assert.False(truncated);
        Assert.Null(FileOps.ReadLineCapped(reader, 10, out _));
    }

    // ── Parameter caps (bughunt iter-3 M1/M5) ─────────────────────────────────────────

    [Fact]
    public void ReadFileEnforcesTheMaxBytesCap()
    {
        // An uncapped max_bytes lets the agent read a huge file into one response — the JSON
        // frame could exceed the shared frame cap (64 MB) and the harness would kill the
        // connection. The cap is refused with a clear message pointing at get_file.
        var result = FileOps.ReadFile(Path.Combine(_root, "a.cs"), Limits.ReadMaxAllowedBytes + 1);
        Assert.Contains("max_bytes exceeds the allowed cap", result);
    }

    [Fact]
    public void GrepEnforcesTheMaxResultsCap()
    {
        // An uncapped max_results lets a broad pattern produce a response larger than the
        // shared frame cap. The cap is refused with a clear message.
        var result = FileOps.Grep("class", _root, null, false, Limits.GrepMaxResultsAllowed + 1);
        Assert.Contains("max_results exceeds the allowed cap", result);
    }
}
