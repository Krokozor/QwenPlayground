using Xunit;
using System.Text;

namespace Remote.Module.Tests;

/// <summary>
/// PtySessions.TrimToUtf8Boundary (bug M4): pty_read must not decode a multi-byte character
/// split in half — the incomplete tail is kept for the next read.
/// </summary>
public class Utf8BoundaryTests
{
    [Fact]
    public void AsciiIsUntouched()
    {
        byte[] data = Encoding.UTF8.GetBytes("hello world");
        Assert.Equal(data.Length, PtySessions.TrimToUtf8Boundary(data, data.Length));
    }

    [Fact]
    public void CompleteMultibyteTextIsUntouched()
    {
        byte[] data = Encoding.UTF8.GetBytes("привет 😀");
        Assert.Equal(data.Length, PtySessions.TrimToUtf8Boundary(data, data.Length));
    }

    [Fact]
    public void TwoByteCharCutInHalfIsTrimmed()
    {
        byte[] data = Encoding.UTF8.GetBytes("привет"); // п=D0 BF, р=D1 80, и=D0 B8, ...
        // Cut after the LEAD byte of 'и' (3rd char): 5 bytes = п+р ("пр") + lone D0 — incomplete.
        int safe = PtySessions.TrimToUtf8Boundary(data, 5);
        Assert.Equal(4, safe); // the lone lead byte is dropped → п+р remain
        Assert.Equal("пр", Encoding.UTF8.GetString(data, 0, safe)); // decodes cleanly
    }

    [Fact]
    public void FourByteCharCutEarlyIsTrimmedToZero()
    {
        byte[] data = Encoding.UTF8.GetBytes("😀"); // F0 9F 98 80
        int safe = PtySessions.TrimToUtf8Boundary(data, 2); // only F0 9F present
        Assert.Equal(0, safe);
    }

    [Fact]
    public void ThreeByteCharCutAfterOneContinuationIsTrimmed()
    {
        // "€" = E2 82 AC (3 bytes). Buffer "x" + E2 82 (one continuation missing):
        // the incomplete tail is dropped, "x" stays.
        byte[] data = [0x78, 0xE2, 0x82];
        Assert.Equal(1, PtySessions.TrimToUtf8Boundary(data, 3));
    }

    [Fact]
    public void InvalidLeadByteIsDropped()
    {
        byte[] data = [0x41, 0xC0]; // 'A' + invalid lead (overlong)
        Assert.Equal(1, PtySessions.TrimToUtf8Boundary(data, 2));
    }

    [Fact]
    public void EmptyAndZeroAreZero()
    {
        Assert.Equal(0, PtySessions.TrimToUtf8Boundary([], 0));
        byte[] data = Encoding.UTF8.GetBytes("x");
        Assert.Equal(0, PtySessions.TrimToUtf8Boundary(data, 0));
    }

    [Fact]
    public void EveryPrefixOfAMultibyteStringDecodesCleanly()
    {
        // Property: for ANY cut point, decoding the trimmed prefix yields valid, complete text.
        string text = "aпривет😀b мир";
        byte[] data = Encoding.UTF8.GetBytes(text);
        for (int cut = 0; cut <= data.Length; cut++)
        {
            int safe = PtySessions.TrimToUtf8Boundary(data, cut);
            Assert.True(safe <= cut);
            string decoded = Encoding.UTF8.GetString(data, 0, safe);
            // No replacement chars: the trimmed prefix is a whole number of characters.
            Assert.DoesNotContain('\uFFFD', decoded);
            // The prefix must be a prefix of the original text.
            Assert.StartsWith(decoded, text);
        }
    }
}
