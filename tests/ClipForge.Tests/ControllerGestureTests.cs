using ClipForge.Core.Hotkeys;
using ClipForge.Core.Settings;
using Xunit;

namespace ClipForge.Tests;

public class ControllerGestureTests
{
    [Theory]
    [InlineData("RB", ControllerButtons.RB)]
    [InlineData("View+RB", ControllerButtons.View | ControllerButtons.RB)]
    [InlineData(" rb + view ", ControllerButtons.View | ControllerButtons.RB)]
    [InlineData("LB+RB+Right stick", ControllerButtons.LB | ControllerButtons.RB | ControllerButtons.RightStick)]
    public void TryParse_ReadsOneButtonOrACombination(string text, ControllerButtons expected)
    {
        Assert.True(ControllerGesture.TryParse(text, out var buttons));
        Assert.Equal(expected, buttons);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Guide")]
    [InlineData("View+")]
    [InlineData("A+B+X+Y")] // more than three
    public void TryParse_RefusesWhatCantBeUsed(string text)
    {
        Assert.False(ControllerGesture.TryParse(text, out _));
    }

    [Fact]
    public void Format_PutsShoulderAndMenuButtonsFirst_AndReadsBack()
    {
        var text = ControllerGesture.Format(ControllerButtons.A | ControllerButtons.View | ControllerButtons.RT);

        Assert.Equal("View+RT+A", text);
        Assert.True(ControllerGesture.TryParse(text, out var buttons));
        Assert.Equal(ControllerButtons.A | ControllerButtons.View | ControllerButtons.RT, buttons);
    }

    [Fact]
    public void Format_ForAPlayStationPad_UsesItsNames_AndReadsBackTheSame()
    {
        var buttons = ControllerButtons.View | ControllerButtons.RB | ControllerButtons.A;

        var text = ControllerGesture.Format(buttons, playStation: true);

        Assert.Equal("Share+R1+Cross", text);
        Assert.True(ControllerGesture.TryParse(text, out var read));
        Assert.Equal(buttons, read);
    }

    [Fact]
    public void TryParse_ReadsTheTouchpad()
    {
        Assert.True(ControllerGesture.TryParse("Touchpad", out var buttons));
        Assert.Equal(ControllerButtons.Touchpad, buttons);
    }

    [Fact]
    public void Detector_FiresOncePerPress_EvenWhileHeld()
    {
        var detector = new ControllerChordDetector(ControllerButtons.View | ControllerButtons.RB);

        Assert.False(detector.Update(ControllerButtons.View));
        Assert.True(detector.Update(ControllerButtons.View | ControllerButtons.RB));
        Assert.False(detector.Update(ControllerButtons.View | ControllerButtons.RB));
        Assert.False(detector.Update(ControllerButtons.View));
        Assert.True(detector.Update(ControllerButtons.View | ControllerButtons.RB));
    }

    [Fact]
    public void Detector_WorksWhileOtherButtonsAreHeld()
    {
        var detector = new ControllerChordDetector(ControllerButtons.RightStick);

        Assert.False(detector.Update(ControllerButtons.RT)); // shooting
        Assert.True(detector.Update(ControllerButtons.RT | ControllerButtons.RightStick));
    }

    [Fact]
    public void Detector_WithNoShortcut_NeverFires()
    {
        var detector = new ControllerChordDetector(ControllerButtons.None);

        Assert.False(detector.Update(ControllerButtons.None));
        Assert.False(detector.Update(ControllerButtons.A));
    }

    [Fact]
    public void Recorder_GivesEverythingHeldTogether_WhenAllIsLetGo()
    {
        var recorder = new ControllerGestureRecorder();

        Assert.Null(recorder.Update(ControllerButtons.None));
        Assert.Null(recorder.Update(ControllerButtons.View));
        Assert.Null(recorder.Update(ControllerButtons.View | ControllerButtons.RB));
        Assert.Null(recorder.Update(ControllerButtons.RB)); // View let go first
        Assert.Equal(ControllerButtons.View | ControllerButtons.RB, recorder.Update(ControllerButtons.None));
    }

    [Fact]
    public void Recorder_OneButtonAlone_IsAOneButtonShortcut()
    {
        var recorder = new ControllerGestureRecorder();

        recorder.Update(ControllerButtons.RightStick);

        Assert.Equal(ControllerButtons.RightStick, recorder.Update(ControllerButtons.None));
    }

    [Fact]
    public void Validate_DropsAControllerShortcutThatCantBeRead()
    {
        var settings = new AppSettings { Hotkeys = new HotkeySettings { ControllerSave = "Guide+A" } };

        var (validated, _) = SettingsValidator.Validate(settings);

        Assert.Equal("", validated.Hotkeys.ControllerSave);
        Assert.Equal("View+RB", SettingsValidator.Validate(settings with { Hotkeys = new HotkeySettings { ControllerSave = "View+RB" } }).Settings.Hotkeys.ControllerSave);
    }
}
