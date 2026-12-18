using ClipForge.Core.Editing;
using Xunit;

namespace ClipForge.Tests;

public class TrimRangeTests
{
    [Fact]
    public void Whole_KeepsAll()
    {
        Assert.True(TrimRange.Whole(30).KeepsAll(30));
    }

    [Fact]
    public void WithStart_PastTheEnd_LeavesTheMinimum()
    {
        var range = TrimRange.Whole(30).WithStart(29.8);

        Assert.Equal(30 - TrimRange.MinimumSeconds, range.Start, 3);
        Assert.False(range.KeepsAll(30));
    }

    [Fact]
    public void WithEnd_BeforeTheStart_LeavesTheMinimum()
    {
        var range = TrimRange.Whole(30).WithStart(10).WithEnd(4, 30);

        Assert.Equal(10 + TrimRange.MinimumSeconds, range.End, 3);
    }

    [Fact]
    public void WithEnd_PastTheClip_StopsAtItsEnd()
    {
        Assert.Equal(30, TrimRange.Whole(30).WithEnd(45, 30).End);
    }

    [Fact]
    public void WithStart_BelowZero_StopsAtTheStart()
    {
        Assert.Equal(0, TrimRange.Whole(30).WithStart(-3).Start);
    }

    [Fact]
    public void KeepsAll_ToleratesAPlayerStoppingJustShortOfTheEnd()
    {
        Assert.True(TrimRange.Whole(30).WithEnd(29.97, 30).KeepsAll(30));
        Assert.False(TrimRange.Whole(30).WithEnd(29.5, 30).KeepsAll(30));
    }
}
