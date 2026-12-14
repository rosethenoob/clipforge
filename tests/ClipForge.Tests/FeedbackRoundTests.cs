using ClipForge.Core.Engine;
using ClipForge.Core.Media;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;

namespace ClipForge.Tests;

public class QualityPresetTests
{
    [Fact]
    public void Apply_SetsAutomaticEncoderCbrAndScaledBitrate()
    {
        var high = QualityPresets.Apply(new EncoderSettings { EncoderId = "x264" }, QualityPreset.High, 1920, 1080, 60);
        Assert.Equal("", high.EncoderId);
        Assert.Equal(RateControlMode.Cbr, high.RateControl);
        Assert.Equal(30_000, high.BitrateKbps);
        Assert.Equal(QualityPreset.High, high.QualityPreset);
    }

    [Fact]
    public void FrameRate_DoesNotChangeTheBitrate()
    {
        Assert.Equal(QualityPresets.BitrateMbps(QualityPreset.High, 2560, 1440, 60),
                     QualityPresets.BitrateMbps(QualityPreset.High, 2560, 1440, 120));
    }

    [Fact]
    public void Presets_AreOrderedAndScaleWithResolution()
    {
        int Mbps(QualityPreset p) => QualityPresets.BitrateMbps(p, 1920, 1080, 60);
        Assert.True(Mbps(QualityPreset.Low) < Mbps(QualityPreset.Medium));
        Assert.True(Mbps(QualityPreset.Medium) < Mbps(QualityPreset.High));
        Assert.True(Mbps(QualityPreset.High) < Mbps(QualityPreset.Max));
        Assert.True(QualityPresets.BitrateMbps(QualityPreset.High, 3840, 2160, 60) > Mbps(QualityPreset.High));
        Assert.True(QualityPresets.BitrateMbps(QualityPreset.High, 1280, 720, 30) < Mbps(QualityPreset.High));
    }

    [Fact]
    public void Detect_ReturnsCustomAfterAHandEdit()
    {
        var medium = QualityPresets.Apply(new EncoderSettings(), QualityPreset.Medium, 1920, 1080, 60);
        Assert.Equal(QualityPreset.Medium, QualityPresets.Detect(medium, 1920, 1080, 60));
        Assert.Equal(QualityPreset.Custom, QualityPresets.Detect(medium with { BitrateKbps = 21_000 }, 1920, 1080, 60));
    }
}

public class SettingsMigrationTests
{
    [Fact]
    public void V1_MonitorBecomesGame_AndSingleAppBecomesList()
    {
        var v1 = new AppSettings
        {
            SchemaVersion = 1,
            Capture = new CaptureSettings { Source = CaptureSource.Monitor },
            Audio = new AudioSettings { CaptureApplication = true, ApplicationWindowSpec = "Discord:Chrome:Discord.exe", GameAudioMode = GameAudioMode.Device },
            Encoder = new EncoderSettings { BitrateKbps = 37_000 },
        };
        var migrated = SettingsMigration.Migrate(v1);
        Assert.Equal(SettingsMigration.CurrentVersion, migrated.SchemaVersion);
        Assert.Equal(CaptureSource.Game, migrated.Capture.Source);
        Assert.True(migrated.Capture.FallbackToMonitor);
        Assert.Equal(GameAudioMode.Process, migrated.Audio.GameAudioMode);
        Assert.Equal(["Discord:Chrome:Discord.exe"], migrated.Audio.ApplicationWindowSpecs);
        Assert.Null(migrated.Audio.ApplicationWindowSpec);
        Assert.Equal(QualityPreset.Custom, migrated.Encoder.QualityPreset);
    }

    [Fact]
    public void CurrentVersion_IsLeftAlone()
    {
        var current = new AppSettings { Capture = new CaptureSettings { Source = CaptureSource.Monitor } };
        Assert.Same(current, SettingsMigration.Migrate(current));
    }

    [Fact]
    public void Validate_KeepsAtMostThreeDistinctApps()
    {
        var input = new AppSettings { Audio = new AudioSettings { ApplicationWindowSpecs = ["a::a.exe", "A::A.EXE", "b::b.exe", "c::c.exe", "d::d.exe", " "] } };
        var (settings, _) = SettingsValidator.Validate(input);
        Assert.Equal(3, settings.Audio.ApplicationWindowSpecs.Count);
    }
}

public class AudioPipelineTests
{
    [Fact]
    public void TrackCount_GrowsWithAppsUpToSix()
    {
        Assert.Equal(4, ReplayMath.AudioTrackCount(new AudioSettings()));
        Assert.Equal(5, ReplayMath.AudioTrackCount(new AudioSettings { ApplicationWindowSpecs = ["a", "b"] }));
        Assert.Equal(6, ReplayMath.AudioTrackCount(new AudioSettings { ApplicationWindowSpecs = ["a", "b", "c", "d"] }));
    }

    [Fact]
    public void ChangingAppCount_RestartsPipeline_ButPresetLabelAloneDoesNot()
    {
        var before = new AppSettings();
        Assert.True(EngineCommands.NeedsPipelineRestart(before, before with { Audio = new AudioSettings { ApplicationWindowSpecs = ["a", "b"] } }));
        Assert.False(EngineCommands.NeedsPipelineRestart(before, before with { Encoder = before.Encoder with { QualityPreset = QualityPreset.Custom } }));
    }

    [Fact]
    public void WindowSpec_EscapesColonsAndHashes()
    {
        Assert.Equal("::RobloxPlayerBeta.exe", EngineCommands.WindowSpecForExecutable("RobloxPlayerBeta.exe"));
        Assert.Equal("a#3Ab#22:c:x.exe", EngineCommands.WindowSpecForExecutable("x.exe", "a:b#", "c"));
    }

    [Fact]
    public void Remix_UsesAllSixTracks()
    {
        var request = new ExportRequest
        {
            Source = "in.mp4", Destination = "out.mp4", StartSeconds = 0, EndSeconds = 5,
            RemixTracks = true, SourceAudioTrackCount = 6, TrackVolumes = [1, 1, 1, 1, 1, 1],
        };
        var filter = string.Join(" ", ExportCommandBuilder.Build(request));
        Assert.Contains("[0:a:5]", filter);
        Assert.Contains("amix=inputs=5", filter);
    }
}

public class SilenceAndLogTests
{
    private static AudioLevels Levels(double game, double mic) => new(game, mic, [], false);

    [Fact]
    public void Silence_WarnsOnlyAfterAFullMinute_AndClearsOnSound()
    {
        var monitor = new SilenceMonitor();
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        monitor.Update(Levels(-90, -20), true, true, t0);
        monitor.Update(Levels(-90, -20), true, true, t0.AddSeconds(59));
        Assert.False(monitor.GameSilent);
        monitor.Update(Levels(-90, -20), true, true, t0.AddSeconds(61));
        Assert.True(monitor.GameSilent);
        Assert.False(monitor.MicSilent);
        monitor.Update(Levels(-12, -20), true, true, t0.AddSeconds(62));
        Assert.False(monitor.GameSilent);
    }

    [Fact]
    public void Silence_IgnoresDisabledSources()
    {
        var monitor = new SilenceMonitor();
        var t0 = DateTime.UtcNow;
        monitor.Update(Levels(-100, -100), false, false, t0);
        monitor.Update(Levels(-100, -100), false, false, t0.AddMinutes(5));
        Assert.False(monitor.GameSilent || monitor.MicSilent);
    }

    [Theory]
    [InlineData("[warning] Failed to initialize module 'obs-nvenc.dll'", true)]
    [InlineData("[warning] Hardware-Accelerated GPU Scheduling enabled on adapter!", true)]
    [InlineData("[error] CoInitializeEx failed: 0x80010106", true)]
    [InlineData("[error] CoInitializeEx failed: 0x8007000E", false)]
    [InlineData("[error] UI task could not be queued, there's no UI task handler!", true)]
    [InlineData("[error] Failed to initialize module 'win-capture.dll'", false)]
    [InlineData("Capture engine exited unexpectedly (code 3).", false)]
    public void LogFilter_HidesOnlyRoutineLines(string line, bool expected) =>
        Assert.Equal(expected, EngineLogFilter.IsExpected(line));
}
