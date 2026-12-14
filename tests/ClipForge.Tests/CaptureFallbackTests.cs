using ClipForge.Core.Engine;
using ClipForge.Core.Settings;

namespace ClipForge.Tests;

/// <summary>
/// The fallback to Windows Graphics Capture used to be lost as soon as any setting was saved,
/// and clips recorded black from then on.
/// </summary>
public class CaptureFallbackTests
{
    [Fact]
    public void SessionCapture_FallbackOn_KeepsWindowsGraphicsCapture() =>
        Assert.Equal(2, EngineCommands.SessionCapture(new CaptureSettings { Method = 0 }, fallbackApplied: true).Method);

    [Fact]
    public void SessionCapture_FallbackOff_SendsAuto() =>
        Assert.Equal(0, EngineCommands.SessionCapture(new CaptureSettings { Method = 0 }, fallbackApplied: false).Method);

    [Fact]
    public void SessionCapture_UserPickedMethod_IsNotReplaced() =>
        Assert.Equal(1, EngineCommands.SessionCapture(new CaptureSettings { Method = 1 }, fallbackApplied: true).Method);
}
