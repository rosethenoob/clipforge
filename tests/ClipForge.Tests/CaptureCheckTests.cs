using ClipForge.Core.Capture;
using Xunit;

namespace ClipForge.Tests;

public class CaptureCheckTests
{
    private const int Size = CaptureCheck.SampleWidth * CaptureCheck.SampleHeight;

    private static byte[] Frame(byte level) => Enumerable.Repeat(level, Size).ToArray();

    // A dark scene: mostly black with a small bright HUD in one corner.
    private static byte[] DarkSceneWithHud(byte hud)
    {
        var frame = Frame(16);
        for (var i = 0; i < Size / 20; i++)
            frame[i] = hud;
        return frame;
    }

    private static byte[] Noise(int seed)
    {
        var random = new Random(seed);
        var frame = new byte[Size];
        random.NextBytes(frame);
        return frame;
    }

    [Fact]
    public void Judge_AllBlackFrames_IsBlack()
    {
        var result = CaptureCheck.Judge([Frame(16), Frame(18), Frame(16)], gameSilent: false);

        Assert.True(result.Black);
        Assert.False(result.Passed);
        Assert.Contains("black", result.Describe("Valorant"));
    }

    [Fact]
    public void Judge_ADarkSceneWithAHud_IsNotBlack()
    {
        var result = CaptureCheck.Judge([DarkSceneWithHud(200), DarkSceneWithHud(180), DarkSceneWithHud(220)], gameSilent: false);

        Assert.False(result.Black);
        Assert.True(result.Passed);
        Assert.Equal("", result.Describe("Valorant"));
    }

    [Fact]
    public void Judge_TheSamePictureEveryTime_IsFrozen()
    {
        var still = Noise(1);

        var result = CaptureCheck.Judge([still, (byte[])still.Clone(), (byte[])still.Clone()], gameSilent: false);

        Assert.True(result.Frozen);
        Assert.False(result.Black);
        Assert.Contains("didn't move", result.Describe("Valorant"));
    }

    [Fact]
    public void Judge_OneFrameThatMoves_IsNotFrozen()
    {
        var still = Noise(1);

        var result = CaptureCheck.Judge([still, (byte[])still.Clone(), Noise(2)], gameSilent: false);

        Assert.False(result.Frozen);
    }

    [Fact]
    public void Judge_SilenceAlone_StillPasses()
    {
        var result = CaptureCheck.Judge([Noise(1), Noise(2)], gameSilent: true);

        Assert.True(result.Silent);
        Assert.True(result.Passed);
    }

    [Fact]
    public void Difference_OfFramesOfDifferentSizes_CountsAsMoving()
    {
        Assert.Equal(double.MaxValue, CaptureCheck.Difference(Frame(16), new byte[10]));
    }

    private static readonly DateTime Start = new(2026, 12, 18, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Blocked_AGameInFrontWithoutTheHook_IsReportedOnceAfterTheWait()
    {
        var tracker = new BlockedCaptureTracker();

        Assert.Null(tracker.Update(Start, "game.exe", hooked: false));
        Assert.Null(tracker.Update(Start + BlockedCaptureTracker.Patience - TimeSpan.FromSeconds(1), "game.exe", hooked: false));
        Assert.Equal("game.exe", tracker.Update(Start + BlockedCaptureTracker.Patience, "game.exe", hooked: false));
        Assert.Null(tracker.Update(Start + BlockedCaptureTracker.Patience * 2, "game.exe", hooked: false));
    }

    [Fact]
    public void Blocked_TheHookAttaching_IsNeverReported()
    {
        var tracker = new BlockedCaptureTracker();

        tracker.Update(Start, "game.exe", hooked: false);

        Assert.Null(tracker.Update(Start + BlockedCaptureTracker.Patience, "game.exe", hooked: true));
        Assert.Null(tracker.Update(Start + BlockedCaptureTracker.Patience * 2, "game.exe", hooked: true));
    }

    [Fact]
    public void Blocked_AltTabbingAway_DoesNotRestartTheWait()
    {
        var tracker = new BlockedCaptureTracker();

        tracker.Update(Start, "game.exe", hooked: false);
        tracker.Update(Start + TimeSpan.FromSeconds(10), null, hooked: false);

        Assert.Equal("game.exe", tracker.Update(Start + BlockedCaptureTracker.Patience, "game.exe", hooked: false));
    }

    [Fact]
    public void Blocked_ADifferentGame_StartsItsOwnWait()
    {
        var tracker = new BlockedCaptureTracker();

        tracker.Update(Start, "first.exe", hooked: false);

        Assert.Null(tracker.Update(Start + BlockedCaptureTracker.Patience, "second.exe", hooked: false));
        Assert.Equal("second.exe", tracker.Update(Start + BlockedCaptureTracker.Patience * 2, "second.exe", hooked: false));
    }

    [Fact]
    public void Store_RemembersResultsAndQuietGames_AcrossInstancesAndCase()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "capture-checks.json");
        var first = new CaptureCheckStore(path);
        first.Remember("Game.exe", new CaptureCheckResult(true, false, false));
        first.Quiet("Other.exe");

        var second = new CaptureCheckStore(path);

        Assert.True(second.WasChecked("game.EXE"));
        Assert.True(second.ResultFor("game.exe")!.Black);
        Assert.True(second.IsQuiet("other.exe"));
        Assert.False(second.WasChecked("other.exe"));
    }

    [Fact]
    public void Store_WithADamagedFile_StartsEmpty()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "capture-checks.json");
        File.WriteAllText(path, "{ not json");

        var store = new CaptureCheckStore(path);

        Assert.False(store.WasChecked("game.exe"));
        store.Remember("game.exe", new CaptureCheckResult(false, false, false));
        Assert.True(new CaptureCheckStore(path).WasChecked("game.exe"));
    }
}
