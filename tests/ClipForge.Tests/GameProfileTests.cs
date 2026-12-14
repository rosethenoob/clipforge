using ClipForge.Core.Settings;

namespace ClipForge.Tests;

public class GameProfileTests
{
    private static GameProfile Profile(ProfileOverrides overrides, params string[] executables) =>
        new("p1", "Test game", executables.Length > 0 ? executables : ["game.exe"], overrides);

    [Fact]
    public void EmptyProfileChangesNothing()
    {
        var global = new AppSettings();
        Assert.Same(global, ProfileResolver.Apply(global, Profile(new ProfileOverrides())));
        Assert.Same(global, ProfileResolver.Apply(global, null));
    }

    [Fact]
    public void OnlyOverriddenValuesChange()
    {
        var global = new AppSettings();
        var effective = ProfileResolver.Apply(global, Profile(new ProfileOverrides { ClipSeconds = 60, MicrophoneEnabled = false, SaveHotkey = "Alt+F8" }));
        Assert.Equal(60, effective.Replay.ClipSeconds);
        Assert.False(effective.Audio.Microphone.Enabled);
        Assert.Equal("Alt+F8", effective.Hotkeys.SaveReplay);
        // Untouched: everything else matches the defaults exactly.
        Assert.Equal(global.Video, effective.Video);
        Assert.Equal(global.Encoder, effective.Encoder);
        Assert.Equal(global.Overlay, effective.Overlay);
        Assert.Equal(global.Hotkeys with { SaveReplay = "Alt+F8" }, effective.Hotkeys);
    }

    [Fact]
    public void LongerClipWidensTheExtensionWindow()
    {
        var effective = ProfileResolver.Apply(new AppSettings(), Profile(new ProfileOverrides { ClipSeconds = 300 }));
        Assert.Equal(300, effective.Replay.ExtensionWindowSeconds);
    }

    [Fact]
    public void NamedPresetFollowsTheProfileResolution()
    {
        var global = new AppSettings(); // High at 1080p
        var effective = ProfileResolver.Apply(global, Profile(new ProfileOverrides { Resolution = new VideoSize(2560, 1440) }));
        Assert.Equal(QualityPresets.BitrateMbps(QualityPreset.High, 2560, 1440, 60) * 1000, effective.Encoder.BitrateKbps);
        Assert.True(effective.Encoder.BitrateKbps > global.Encoder.BitrateKbps);

        var low = ProfileResolver.Apply(global, Profile(new ProfileOverrides { Quality = QualityPreset.Low }));
        Assert.Equal(QualityPreset.Low, low.Encoder.QualityPreset);
        Assert.Equal(QualityPresets.BitrateMbps(QualityPreset.Low, 1920, 1080, 60) * 1000, low.Encoder.BitrateKbps);
    }

    [Fact]
    public void CustomEncoderIsKeptWhenOnlyTheSizeChanges()
    {
        var global = new AppSettings { Encoder = new EncoderSettings { QualityPreset = QualityPreset.Custom, BitrateKbps = 12_345 } };
        var effective = ProfileResolver.Apply(global, Profile(new ProfileOverrides { Resolution = new VideoSize(3840, 2160) }));
        Assert.Equal(12_345, effective.Encoder.BitrateKbps);
    }

    [Fact]
    public void SplitSendsOverriddenEditsToTheProfileAndTheRestToTheDefaults()
    {
        var global = new AppSettings();
        var overrides = new ProfileOverrides { ClipSeconds = 60, Resolution = new VideoSize(2560, 1440) };
        var effective = ProfileResolver.Apply(global, Profile(overrides));

        // Clip length is the profile's; overlay is a default.
        var edited = effective with
        {
            Replay = effective.Replay with { ClipSeconds = 90 },
            Overlay = effective.Overlay with { Enabled = false },
        };
        var (nextGlobal, nextOverrides) = ProfileResolver.Split(edited, global, overrides);

        Assert.Equal(90, nextOverrides.ClipSeconds);
        Assert.Equal(global.Replay.ClipSeconds, nextGlobal.Replay.ClipSeconds);
        Assert.False(nextGlobal.Overlay.Enabled);
        Assert.Null(nextOverrides.OverlayEnabled);
        // The profile's size and its derived bitrate never leak into the defaults.
        Assert.Equal(global.Video, nextGlobal.Video);
        Assert.Equal(global.Encoder, nextGlobal.Encoder);
        Assert.Equal(new VideoSize(2560, 1440), nextOverrides.Resolution);
    }

    [Theory]
    [InlineData("VALORANT-Win64-Shipping.exe")]
    [InlineData("valorant-win64-shipping.EXE")]
    [InlineData("VALORANT-Win64-Shipping")]
    [InlineData(@"C:\Riot Games\VALORANT\live\ShooterGame\Binaries\Win64\VALORANT-Win64-Shipping.exe")]
    public void MatchesByExecutableNameOnly(string executable)
    {
        var profiles = new[] { Profile(new ProfileOverrides(), "other.exe"), Profile(new ProfileOverrides(), "VALORANT-Win64-Shipping.exe") with { Id = "valorant" } };
        Assert.Equal("valorant", ProfileResolver.Match(profiles, executable)?.Id);
    }

    [Fact]
    public void NoMatchForUnknownOrEmpty()
    {
        var profiles = new[] { Profile(new ProfileOverrides(), "game.exe") };
        Assert.Null(ProfileResolver.Match(profiles, "notepad.exe"));
        Assert.Null(ProfileResolver.Match(profiles, ""));
        Assert.Null(ProfileResolver.Match(profiles, null));
    }

    [Fact]
    public void SanitizeClampsAndDropsBadValues()
    {
        var raw = new GameProfile("../evil", "  ", [@"C:\x\Game.exe", "game.EXE", "", "a<b.exe"], new ProfileOverrides
        {
            ClipSeconds = 99_999,
            Fps = 75,
            MicrophoneVolume = 9,
            SaveHotkey = "Banana+Q",
            LibraryRoot = @"relative\folder",
            Quality = QualityPreset.Custom,
        });
        var (profile, notes) = ProfileResolver.Sanitize(raw);

        Assert.NotEqual("../evil", profile.Id);
        Assert.DoesNotContain('.', profile.Id);
        Assert.Equal("Game", profile.Name);
        Assert.Equal(["Game.exe"], profile.Executables);
        Assert.Equal(1200, profile.Overrides.ClipSeconds);
        Assert.Equal(60, profile.Overrides.Fps);
        Assert.Equal(2.0, profile.Overrides.MicrophoneVolume);
        Assert.Null(profile.Overrides.SaveHotkey);
        Assert.Null(profile.Overrides.LibraryRoot);
        Assert.Null(profile.Overrides.Quality);
        Assert.NotEmpty(notes);
        Assert.All(notes, n => Assert.StartsWith("Game:", n));
    }

    [Fact]
    public void SanitizeLeavesAGoodProfileAlone()
    {
        var good = new GameProfile("abc123", "Apex", ["r5apex.exe"], new ProfileOverrides { ClipSeconds = 60, Fps = 120, AppTracks = ["Discord:Chrome_WidgetWin_1:Discord.exe"] });
        var (profile, notes) = ProfileResolver.Sanitize(good);
        Assert.Equal(good, profile);
        Assert.Empty(notes);
    }

    [Fact]
    public void StoreRoundTripsAndQuarantinesBadFiles()
    {
        var directory = TestPaths.NewTempDirectory();
        var store = new ProfileStore(directory);
        var apex = new GameProfile("apex", "Apex", ["r5apex.exe"], new ProfileOverrides { ClipSeconds = 60, Resolution = new VideoSize(2560, 1440), OverlayCorner = OverlayCorner.BottomLeft });
        store.Save(apex);
        File.WriteAllText(Path.Combine(directory, "broken.json"), "{ not json");

        var loaded = store.LoadAll();
        Assert.Equal([apex], loaded.Profiles);
        Assert.Single(loaded.Notes);
        Assert.False(File.Exists(Path.Combine(directory, "broken.json")));
        Assert.Single(Directory.GetFiles(directory, "broken.invalid-*"));

        store.Delete("apex");
        Assert.Empty(store.LoadAll().Profiles);
    }

    [Fact]
    public void StoreRefusesIdsThatAreNotPlainNames()
    {
        var store = new ProfileStore(TestPaths.NewTempDirectory());
        Assert.Throws<ArgumentException>(() => store.Delete(@"..\settings"));
        Assert.Throws<ArgumentException>(() => store.Delete("settings.json"));
    }

    [Fact]
    public void ExportImportGivesANewId()
    {
        var directory = TestPaths.NewTempDirectory();
        var path = Path.Combine(directory, "apex.cfprofile.json");
        var apex = new GameProfile("apex", "Apex", ["r5apex.exe"], new ProfileOverrides { ClipSeconds = 45, Quality = QualityPreset.Max });
        ProfileStore.Export(apex, path);

        var (imported, notes) = ProfileStore.Import(path);
        Assert.Empty(notes);
        Assert.NotEqual(apex.Id, imported.Id);
        Assert.Equal(apex with { Id = imported.Id }, imported);
    }

    private static InputOverlaySettings Overlay(string id) => new() { Id = id, Preset = "bundled/" + id };

    [Fact]
    public void ProfileOverlaysReplaceTheDefaultOnes()
    {
        var global = new AppSettings { Plugins = new PluginSettings { InputOverlays = [Overlay("keyboard"), Overlay("mouse")] } };

        Assert.Equal(global.Plugins, ProfileResolver.Apply(global, Profile(new ProfileOverrides { ClipSeconds = 60 })).Plugins);
        Assert.Equal([Overlay("pad")], ProfileResolver.Apply(global, Profile(new ProfileOverrides { InputOverlays = [Overlay("pad")] })).Plugins.InputOverlays);
        // An empty list means "none in this game", which isn't the same as following the defaults.
        Assert.Empty(ProfileResolver.Apply(global, Profile(new ProfileOverrides { InputOverlays = [] })).Plugins.InputOverlays);
        Assert.False(new ProfileOverrides { InputOverlays = [] }.IsEmpty);
    }

    [Fact]
    public void NoOverlaysInAGameKeepsItsOwnForLater()
    {
        var global = new AppSettings { Plugins = new PluginSettings { InputOverlays = [Overlay("keyboard")] } };
        var own = ProfileOverlayChoice.With(new ProfileOverrides(), ProfileOverlays.Own, global.Plugins.InputOverlays);
        Assert.Equal([Overlay("keyboard")], own.InputOverlays!); // starts as a copy of the defaults
        own = own with { InputOverlays = [Overlay("pad")] };

        var none = ProfileOverlayChoice.With(own, ProfileOverlays.None, global.Plugins.InputOverlays);
        Assert.Empty(ProfileResolver.Apply(global, Profile(none)).Plugins.InputOverlays);
        Assert.False(none.IsEmpty);

        var followsDefaults = ProfileOverlayChoice.With(none, ProfileOverlays.Default, global.Plugins.InputOverlays);
        Assert.Equal(global.Plugins, ProfileResolver.Apply(global, Profile(followsDefaults)).Plugins);
        Assert.Equal([Overlay("pad")], ProfileOverlayChoice.With(followsDefaults, ProfileOverlays.Own, []).InputOverlays!);
    }

    [Fact]
    public void ProfilesFromBeforeTheOverlayChoiceKeepTheirOverlays()
    {
        Assert.Equal(ProfileOverlays.Default, ProfileOverlayChoice.Of(new ProfileOverrides()));
        Assert.Equal(ProfileOverlays.Own, ProfileOverlayChoice.Of(new ProfileOverrides { InputOverlays = [Overlay("pad")] }));
        // Picking what's already in use must not count as a change to save.
        var untouched = new ProfileOverrides();
        Assert.Same(untouched, ProfileOverlayChoice.With(untouched, ProfileOverlays.Default, []));
    }

    [Fact]
    public void ProfileOverlaysDontLeakIntoTheDefaults()
    {
        var global = new AppSettings { Plugins = new PluginSettings { InputOverlays = [Overlay("keyboard")] } };
        var profile = Profile(new ProfileOverrides { InputOverlays = [Overlay("pad")] });
        var edited = ProfileResolver.Apply(global, profile) with { General = new GeneralSettings { SoundVolume = 10 } };

        var (nextGlobal, overrides) = ProfileResolver.Split(edited, global, profile.Overrides);

        Assert.Equal(global.Plugins, nextGlobal.Plugins);
        Assert.Equal(profile.Overrides, overrides);
    }

    [Fact]
    public void ChangingOnlyOverlaysNeverRestartsReplay()
    {
        var global = new AppSettings();
        var effective = ProfileResolver.Apply(global, Profile(new ProfileOverrides { InputOverlays = [Overlay("pad")] }));
        Assert.False(ClipForge.Core.Engine.EngineCommands.NeedsPipelineRestart(global, effective));
    }

    [Fact]
    public void ProfileOverlaysAreClampedAndSurviveTheFile()
    {
        var wild = Enumerable.Range(0, 9).Select(i => Overlay("o" + i) with { Height = 50, MouseSensitivity = -3 }).ToList();
        var (clean, _) = ProfileResolver.Sanitize(Profile(new ProfileOverrides { InputOverlays = wild }));
        Assert.Equal(PluginSettings.MaxInputOverlays, clean.Overrides.InputOverlays!.Count);
        Assert.All(clean.Overrides.InputOverlays, o => Assert.Equal((1.0, 1), (o.Height, o.MouseSensitivity)));

        var directory = Directory.CreateTempSubdirectory("clipforge-profile-overlays-").FullName;
        try
        {
            var store = new ProfileStore(directory);
            store.Save(clean);
            Assert.Equal(clean, Assert.Single(store.LoadAll().Profiles));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ExitGraceIsClamped()
    {
        var (validated, corrections) = SettingsValidator.Validate(new AppSettings { General = new GeneralSettings { ProfileExitGraceSeconds = 5000 } });
        Assert.Equal(600, validated.General.ProfileExitGraceSeconds);
        Assert.Single(corrections);
        Assert.Equal(60, new AppSettings().General.ProfileExitGraceSeconds);
    }

    [Fact]
    public void ImportRejectsOtherJson()
    {
        var path = Path.Combine(TestPaths.NewTempDirectory(), "settings.json");
        File.WriteAllText(path, """{ "replay": { "clipSeconds": 30 } }""");
        Assert.Throws<InvalidDataException>(() => ProfileStore.Import(path));
        File.WriteAllText(path, "nope");
        Assert.Throws<InvalidDataException>(() => ProfileStore.Import(path));
    }
}

public class SetupRecommendationTests
{
    [Fact]
    public void HardwareEncoderRecommends1080p60EvenOnABigMonitor()
    {
        var choices = SetupRecommendation.Choices(true, 3840, 2160);
        var recommended = choices[SetupRecommendation.RecommendedIndex];
        Assert.Equal((1920, 1080, 60), (recommended.Width, recommended.Height, recommended.Fps));
        Assert.Equal(1440, choices[2].Height); // sharper uses the big monitor
    }

    [Fact]
    public void SharperNeverExceedsTheMonitor()
    {
        var sharper = SetupRecommendation.Choices(true, 1920, 1080)[2];
        Assert.Equal(1080, sharper.Height);
        Assert.Equal(QualityPreset.Max, sharper.Preset);
    }

    [Fact]
    public void ProcessorEncodingRecommends30Fps()
    {
        var recommended = SetupRecommendation.Choices(false, 2560, 1440)[SetupRecommendation.RecommendedIndex];
        Assert.Equal(30, recommended.Fps);
    }

    [Fact]
    public void ChoiceAppliesSizeAndMatchingEncoderValues()
    {
        var choice = SetupRecommendation.Choices(true, 2560, 1440)[2];
        var settings = choice.ApplyTo(new AppSettings());
        Assert.Equal((2560, 1440, 60), (settings.Video.OutputWidth, settings.Video.OutputHeight, settings.Video.Fps));
        Assert.Equal(QualityPresets.BitrateMbps(QualityPreset.High, 2560, 1440, 60) * 1000, settings.Encoder.BitrateKbps);
        Assert.Equal(2, SetupRecommendation.IndexOf(SetupRecommendation.Choices(true, 2560, 1440), settings));
        Assert.Equal(SetupRecommendation.RecommendedIndex, SetupRecommendation.IndexOf([], settings));
    }

    [Theory]
    [InlineData("KG241Y S: 1920x1080 @ 2560,129", 1920, 1080)]
    [InlineData("AG276QZD2: 2560x1440 @ 0,0 (Primary Monitor)", 2560, 1440)]
    [InlineData("Unknown display", 0, 0)]
    public void ReadsMonitorSizeFromItsLabel(string label, int width, int height) =>
        Assert.Equal((width, height), SetupRecommendation.SizeFromMonitorLabel(label));
}
