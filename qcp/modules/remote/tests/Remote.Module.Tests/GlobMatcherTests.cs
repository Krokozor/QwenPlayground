using Xunit;
namespace Remote.Module.Tests;

/// <summary>
/// GlobMatcher semantics (ripgrep/git convention): a pattern WITHOUT separators matches the
/// file name at any depth; a pattern WITH separators matches the full relative path.
/// </summary>
public class GlobMatcherTests
{
    [Theory]
    // name-only patterns match at any depth
    [InlineData("*.cs", "src/a/Foo.cs", true)]
    [InlineData("*.cs", "Foo.cs", true)]
    [InlineData("*.cs", "src/a/Foo.txt", false)]
    // ** crosses segments; **/ means zero-or-more segments
    [InlineData("**/*.cs", "a/b/Foo.cs", true)]
    [InlineData("**/*.cs", "Foo.cs", true)]
    [InlineData("**/*.cs", "a/b/Foo.txt", false)]
    // path patterns match the full relative path
    [InlineData("src/*.cs", "src/Foo.cs", true)]
    [InlineData("src/*.cs", "src/a/Foo.cs", false)]   // * does not cross /
    [InlineData("src/*.cs", "other/src/Foo.cs", false)]
    [InlineData("docs/**", "docs/a/b.txt", true)]     // trailing ** = anything below
    [InlineData("docs/**", "src/a.txt", false)]
    // ? = exactly one char
    [InlineData("a?c.cs", "abc.cs", true)]
    [InlineData("a?c.cs", "ac.cs", false)]
    [InlineData("a?c.cs", "abbc.cs", false)]
    // case-insensitive (Windows convention)
    [InlineData("*.cs", "FOO.CS", true)]
    [InlineData("SRC/*.cs", "src/foo.cs", true)]
    public void MatchSemantics(string pattern, string relativePath, bool expected)
    {
        var matcher = new FileOps.GlobMatcher(pattern);
        Assert.Equal(expected, matcher.Match(relativePath));
    }

    [Theory]
    [InlineData(@"src\Foo.cs")]  // backslash separators normalize to /
    public void BackslashSeparatorsNormalize(string pathWithBackslashes)
    {
        var matcher = new FileOps.GlobMatcher("src/*.cs");
        Assert.True(matcher.Match(pathWithBackslashes));
    }

    // ── Match timeout (bughunt iter-3 H2) ─────────────────────────────────────────────

    [Fact]
    public void PathologicalPatternTimesOutInsteadOfSpinning()
    {
        // A glob pattern with repeated '*a' backtracks catastrophically over a long path (the
        // same family grep got a timeout for in iter-2 H2). With a match timeout the regex
        // aborts instead of spinning forever. Production uses Limits.GlobMatchTimeoutSec;
        // the test seam uses a short one so the test stays fast.
        var matcher = new FileOps.GlobMatcher(
            string.Concat(Enumerable.Repeat("*a", 24)) + "x",
            TimeSpan.FromMilliseconds(200));
        string longPath = new string('a', 220); // no 'x' → must fail after full backtrack
        Assert.Throws<System.Text.RegularExpressions.RegexMatchTimeoutException>(
            () => matcher.Match(longPath));
    }

    [Fact]
    public void NormalPatternIsUnaffectedByTheTimeout()
    {
        var matcher = new FileOps.GlobMatcher("*.cs", TimeSpan.FromMilliseconds(200));
        Assert.True(matcher.Match("src/a/Foo.cs"));
        Assert.False(matcher.Match("src/a/Foo.txt"));
    }
}
