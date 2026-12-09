using Xunit;
namespace Remote.Module.Tests;

/// <summary>
/// DesktopControl.ComputeWheelChunks (bug B1): the wheel-event plan for a logical scroll.
/// The old (ushort) cast wrapped at |delta|>546 and inverted the direction; the plan must be
/// sign-correct, capped per event, and lossless.
/// </summary>
public class ScrollChunkTests
{
    [Fact]
    public void ZeroDeltaProducesNoEvents()
    {
        Assert.Empty(DesktopControl.ComputeWheelChunks(0));
    }

    [Fact]
    public void SingleNotchDown()
    {
        var chunks = DesktopControl.ComputeWheelChunks(1); // positive = down (API)
        Assert.Equal([-120], chunks);                      // Win32 wheel: positive = up
    }

    [Fact]
    public void SingleNotchUp()
    {
        Assert.Equal([120], DesktopControl.ComputeWheelChunks(-1));
    }

    [Fact]
    public void LargeDeltaIsSplitIntoCappedChunks()
    {
        // The old code wrapped here: (ushort)(-1000*120) inverted the sign.
        var chunks = DesktopControl.ComputeWheelChunks(1000);
        Assert.NotEmpty(chunks);
        Assert.All(chunks, c => Assert.InRange(c, -1200, 1200));
        Assert.All(chunks, c => Assert.True(c < 0, "scrolling down must produce negative wheel units"));
        Assert.Equal(-1000 * 120, chunks.Sum()); // lossless
    }

    [Fact]
    public void LargeNegativeDeltaIsSignCorrect()
    {
        var chunks = DesktopControl.ComputeWheelChunks(-5000);
        Assert.All(chunks, c => Assert.True(c > 0, "scrolling up must produce positive wheel units"));
        Assert.Equal(5000 * 120, chunks.Sum());
    }

    [Fact]
    public void ChunksAreMultiplesOfOneNotch()
    {
        foreach (var delta in new[] { 1, 7, 120, 547, 546, 10000 })
        {
            var chunks = DesktopControl.ComputeWheelChunks(delta);
            Assert.All(chunks, c => Assert.Equal(0, c % 120));
            Assert.Equal(-delta * 120, chunks.Sum());
        }
    }
}
