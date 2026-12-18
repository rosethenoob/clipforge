using ClipForge.Core.Settings;
using Xunit;

namespace ClipForge.Tests;

public class OverlayLayoutTests
{
    [Theory]
    [InlineData(OverlaySize.Small, 1.0)]
    [InlineData(OverlaySize.Medium, 1.35)]
    [InlineData(OverlaySize.Large, 1.8)]
    public void ScaleOf_WithoutAScale_FollowsTheOldSize(OverlaySize size, double expected)
    {
        Assert.Equal(expected, OverlayLayout.ScaleOf(new OverlaySettings { Size = size }));
    }

    [Fact]
    public void ScaleOf_UsesTheSlider_WithinItsLimits()
    {
        Assert.Equal(2.0, OverlayLayout.ScaleOf(new OverlaySettings { Size = OverlaySize.Small, Scale = 2.0 }));
        Assert.Equal(OverlayLayout.MaxScale, OverlayLayout.ScaleOf(new OverlaySettings { Scale = 9 }));
    }

    [Theory]
    [InlineData(OverlayCorner.TopLeft, 0, 0)]
    [InlineData(OverlayCorner.TopRight, 1, 0)]
    [InlineData(OverlayCorner.BottomLeft, 0, 1)]
    [InlineData(OverlayCorner.BottomRight, 1, 1)]
    public void AnchorOf_ACorner(OverlayCorner corner, double x, double y)
    {
        Assert.Equal((x, y), OverlayLayout.AnchorOf(new OverlaySettings { Corner = corner }));
    }

    [Fact]
    public void AnchorOf_ADraggedPosition_WinsOverTheCorner()
    {
        Assert.Equal((0.25, 0.75), OverlayLayout.AnchorOf(new OverlaySettings { Corner = OverlayCorner.TopRight, PositionX = 0.25, PositionY = 0.75 }));
    }

    [Fact]
    public void Place_KeepsTheOverlayOnScreen_AtEveryAnchor()
    {
        Assert.Equal((100, 50), OverlayLayout.Place(100, 50, 1920, 1040, 300, 80, (0, 0)));
        Assert.Equal((100 + 1620, 50 + 960), OverlayLayout.Place(100, 50, 1920, 1040, 300, 80, (1, 1)));
        Assert.Equal((100 + 810, 50 + 480), OverlayLayout.Place(100, 50, 1920, 1040, 300, 80, (0.5, 0.5)));
    }

    [Fact]
    public void Place_AnOverlayWiderThanTheScreen_StartsAtItsEdge()
    {
        Assert.Equal(0, OverlayLayout.Place(0, 0, 200, 100, 300, 80, (1, 1)).Left);
    }

    [Fact]
    public void Valid_DropsHalfAPositionAndBadColors_AndClampsOpacity()
    {
        var valid = OverlayLayout.Valid(new OverlaySettings { PositionX = 0.4, Opacity = 0.05, BackgroundColor = "blue", TextColor = "#ffd84a" });

        Assert.Null(valid.PositionX);
        Assert.Null(valid.PositionY);
        Assert.Equal(OverlayLayout.MinOpacity, valid.Opacity);
        Assert.Equal("", valid.BackgroundColor);
        Assert.Equal("#ffd84a", valid.TextColor);
    }

    [Fact]
    public void AProfileCorner_ClearsADraggedPosition_AndSavingKeepsTheDefaultsOne()
    {
        var global = new AppSettings { Overlay = new OverlaySettings { PositionX = 0.3, PositionY = 0.6 } };
        var profile = new GameProfile("p", "P", ["game.exe"], new ProfileOverrides { OverlayCorner = OverlayCorner.BottomLeft });

        var inUse = ProfileResolver.Apply(global, profile);
        var (nextGlobal, _) = ProfileResolver.Split(inUse, global, profile.Overrides);

        Assert.Equal((0, 1), OverlayLayout.AnchorOf(inUse.Overlay));
        Assert.Equal((0.3, 0.6), OverlayLayout.AnchorOf(nextGlobal.Overlay));
    }
}
