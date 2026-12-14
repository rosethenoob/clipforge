using System.Text.Json;
using ClipForge.Core.Engine;
using ClipForge.Core.Settings;

namespace ClipForge.Tests;

public sealed class AppTrackVolumeTests
{
    private static AudioSettings WithDiscord(double volume) => new()
    {
        ApplicationWindowSpecs = ["::Discord.exe", "::Spotify.exe"],
        ApplicationVolumes = new Dictionary<string, double> { ["::Discord.exe"] = volume },
    };

    [Fact]
    public void EngineCommand_SendsEachAppsVolume_DefaultingToFull()
    {
        var json = JsonDocument.Parse(EngineCommands.Audio(WithDiscord(0.4)).ToJsonString()).RootElement;
        var apps = json.GetProperty("applications").EnumerateArray().ToList();
        Assert.Equal(0.4, apps[0].GetProperty("volume").GetDouble());
        Assert.Equal(1.0, apps[1].GetProperty("volume").GetDouble());
    }

    [Fact]
    public void Validator_ClampsVolumes()
    {
        var settings = new AppSettings { Audio = WithDiscord(9) with { ApplicationVolumes = new Dictionary<string, double> { ["::Discord.exe"] = 9, ["::Spotify.exe"] = double.NaN } } };
        var (validated, _) = SettingsValidator.Validate(settings);
        Assert.Equal(2.0, validated.Audio.VolumeFor("::Discord.exe"));
        Assert.Equal(1.0, validated.Audio.VolumeFor("::Spotify.exe"));
    }

    [Fact]
    public void VolumeChange_IsASettingsChange_ButNotAPipelineRestart()
    {
        var before = new AppSettings { Audio = WithDiscord(1.0) };
        var after = new AppSettings { Audio = WithDiscord(0.5) };
        Assert.NotEqual(before.Audio, after.Audio);
        Assert.False(EngineCommands.NeedsPipelineRestart(before, after));
    }

    [Fact]
    public void Volumes_SurviveAJsonRoundTrip()
    {
        var text = JsonSerializer.Serialize(WithDiscord(0.65));
        var back = JsonSerializer.Deserialize<AudioSettings>(text)!;
        Assert.Equal(0.65, back.VolumeFor("::Discord.exe"));
    }
}
