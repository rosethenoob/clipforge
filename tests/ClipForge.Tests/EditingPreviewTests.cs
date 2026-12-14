using ClipForge.Core.Editing;
using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>Live-preview and voiceover helpers that don't need WPF: frame lookup, fades, microphone choice.</summary>
public class EditingPreviewTests
{
    private const long S = Ticks.PerSecond;

    private static Timeline OneClip(TimelineClip clip) => new() { Clips = [clip] };

    private static TimelineClip Clip(long sourceIn, long sourceOut) => new()
    {
        Id = "c", MediaId = "m", SourceIn = sourceIn, Duration = sourceOut - sourceIn,
    };

    [Fact]
    public void SourceTimeAt_ForwardClipCountsUpFromItsInPoint()
    {
        var t = OneClip(Clip(2 * S, 6 * S));
        Assert.Equal(3 * S, TimelineLayout.SourceTimeAt(t, 0, 1 * S));
    }

    [Fact]
    public void SourceTimeAt_BackwardClipCountsDownFromItsOutPoint()
    {
        var t = OneClip(Clip(2 * S, 6 * S) with { Reverse = true });
        Assert.Equal(6 * S, TimelineLayout.SourceTimeAt(t, 0, 0));
        Assert.Equal(5 * S, TimelineLayout.SourceTimeAt(t, 0, 1 * S));
        Assert.Equal(2 * S, TimelineLayout.SourceTimeAt(t, 0, 4 * S));
    }

    [Fact]
    public void SourceTimeAt_FreezeFrameAlwaysShowsItsOneFrame()
    {
        var t = OneClip(Clip(3 * S, 3 * S) with { Hold = true, Duration = 2 * S });
        Assert.Equal(3 * S, TimelineLayout.SourceTimeAt(t, 0, 0));
        Assert.Equal(3 * S, TimelineLayout.SourceTimeAt(t, 0, 1500 * 1000));
    }

    [Fact]
    public void FadeGainAt_RampsInAndOutLinearly()
    {
        var audio = new AudioClip { Id = "a", MediaId = "m", Start = 10 * S, Duration = 10 * S, FadeIn = 2 * S, FadeOut = 4 * S };
        Assert.Equal(0, audio.FadeGainAt(10 * S), 3);
        Assert.Equal(0.5, audio.FadeGainAt(11 * S), 3);
        Assert.Equal(1, audio.FadeGainAt(15 * S), 3);
        Assert.Equal(0.5, audio.FadeGainAt(18 * S), 3);
        Assert.Equal(0, audio.FadeGainAt(20 * S), 3);
    }

    [Fact]
    public void FadeGainAt_NoFadesIsFullVolume() =>
        Assert.Equal(1, new AudioClip { Id = "a", MediaId = "m", Duration = S }.FadeGainAt(S / 2), 3);

    private const string Listing = """
        [in#0 @ 000001] "Logi Capture" (video)
        [in#0 @ 000001]   Alternative name "@device_sw_{860BB310}"
        [in#0 @ 000001] "Mic In (Elgato Wave:3)" (audio)
        [in#0 @ 000001]   Alternative name "@device_cm_{33D9A762}\wave_{C849F500}"
        [in#0 @ 000001] "Headset Microphone (Oculus Virtual Audio Device)" (audio)
        dummy: Immediate exit requested
        """;

    [Fact]
    public void ParseAudioDevices_KeepsOnlyAudioNames() =>
        Assert.Equal(["Mic In (Elgato Wave:3)", "Headset Microphone (Oculus Virtual Audio Device)"], DirectShowDevices.ParseAudioDevices(Listing));

    [Theory]
    [InlineData("Mic In (Elgato Wave:3)", "Mic In (Elgato Wave:3)")]
    [InlineData("mic in (elgato wave:3)", "Mic In (Elgato Wave:3)")]
    [InlineData("Headset Microphone (Oculus Virtual Audio Device) extra", "Headset Microphone (Oculus Virtual Audio Device)")]
    [InlineData("Something unplugged", "Mic In (Elgato Wave:3)")]
    [InlineData(null, "Mic In (Elgato Wave:3)")]
    public void PickDevice_PrefersTheWindowsDefaultAndFallsBackToTheFirst(string? preferred, string expected) =>
        Assert.Equal(expected, DirectShowDevices.PickDevice(DirectShowDevices.ParseAudioDevices(Listing), preferred));

    [Fact]
    public void InputFor_UsesTheMonikerSoColonsInNamesWork()
    {
        var monikers = DirectShowDevices.ParseMonikers(Listing);
        Assert.Equal(@"audio=@device_cm_{33D9A762}\wave_{C849F500}", DirectShowDevices.InputFor("Mic In (Elgato Wave:3)", monikers));
        // Listed without an alternative name: falls back to the plain name.
        Assert.Equal("audio=Headset Microphone (Oculus Virtual Audio Device)", DirectShowDevices.InputFor("Headset Microphone (Oculus Virtual Audio Device)", monikers));
        Assert.DoesNotContain("Logi Capture", monikers.Keys);
    }

    [Fact]
    public void PickDevice_NoMicrophones_IsNull() => Assert.Null(DirectShowDevices.PickDevice([], "Mic"));
}
