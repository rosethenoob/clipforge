using ClipForge.Core.Media;
using ClipForge.Core.Settings;
using Xunit;

namespace ClipForge.Tests;

public class OverlayHotfixTests
{
    [Theory]
    [InlineData(-20, 1.0, 100, -20)]       // slider where it was saved
    [InlineData(-20, 1.0, 50, -26.02)]     // half as loud
    [InlineData(-20, 0.5, 100, -13.98)]    // twice as loud as saved
    [InlineData(-20, 0.0, 100, -20)]       // saved at 0: nothing to scale
    public void AtSlider_ShiftsTheMeasuredLevelByTheSliderChange(double measured, double saved, double slider, double expected)
    {
        Assert.Equal(expected, MeterLevel.AtSlider(measured, saved, slider), 2);
    }

    [Fact]
    public void AtSlider_TurnedDownToZero_IsSilent()
    {
        Assert.Equal(double.NegativeInfinity, MeterLevel.AtSlider(-20, 1.0, 0));
    }

    [Fact]
    public void AProfile_SetsTheOverlaysLook_AndSavingKeepsTheDefaultsOwn()
    {
        var global = new AppSettings { Overlay = new OverlaySettings { Scale = 1.35, Opacity = 1, BackgroundColor = "", TextColor = "#FFFFFF" } };
        var profile = new GameProfile("p", "P", ["game.exe"], new ProfileOverrides
        {
            OverlayScale = 2.0, OverlayOpacity = 0.5, OverlayBackgroundColor = "#0F1C3A", OverlayTextColor = "",
        });

        var inUse = ProfileResolver.Apply(global, profile);
        var (nextGlobal, overrides) = ProfileResolver.Split(inUse, global, profile.Overrides);

        Assert.Equal((2.0, 0.5, "#0F1C3A", ""), (inUse.Overlay.Scale!.Value, inUse.Overlay.Opacity, inUse.Overlay.BackgroundColor, inUse.Overlay.TextColor));
        Assert.Equal(global.Overlay, nextGlobal.Overlay);
        Assert.Equal(profile.Overrides, overrides);
    }

    [Fact]
    public void AProfile_CanPutTheOverlayOnItsOwnSpot_InPlaceOfACorner()
    {
        var global = new AppSettings { Overlay = new OverlaySettings { Corner = OverlayCorner.TopRight, PositionX = 0.1, PositionY = 0.1 } };
        var spot = new GameProfile("p", "P", ["game.exe"], new ProfileOverrides { OverlayPositionX = 0.4, OverlayPositionY = 0.75 });
        var corner = new GameProfile("p", "P", ["game.exe"], new ProfileOverrides { OverlayCorner = OverlayCorner.BottomLeft });

        var atSpot = ProfileResolver.Apply(global, spot).Overlay;
        var atCorner = ProfileResolver.Apply(global, corner).Overlay;
        var (nextGlobal, overrides) = ProfileResolver.Split(ProfileResolver.Apply(global, spot), global, spot.Overrides);

        Assert.Equal((0.4, 0.75), (atSpot.PositionX!.Value, atSpot.PositionY!.Value));
        Assert.Equal((OverlayCorner.BottomLeft, (double?)null), (atCorner.Corner, atCorner.PositionX));
        Assert.Equal(global.Overlay, nextGlobal.Overlay);
        Assert.Equal(spot.Overrides, overrides);
    }

    [Fact]
    public void AProfile_WithOutOfRangeOverlayValues_IsKeptInsideTheLimits()
    {
        var profile = new GameProfile("p", "P", ["game.exe"], new ProfileOverrides { OverlayScale = 9, OverlayOpacity = 0, OverlayBackgroundColor = "blue" });

        var overlay = ProfileResolver.Apply(new AppSettings(), profile).Overlay;

        Assert.Equal(OverlayLayout.MaxScale, overlay.Scale);
        Assert.Equal(OverlayLayout.MinOpacity, overlay.Opacity);
        Assert.Equal("", overlay.BackgroundColor);
    }
}
