using System.Text.Json;
using System.Text.Json.Nodes;
using ClipForge.Core.Engine;
using ClipForge.Core.Plugins;
using ClipForge.Core.Settings;
using Xunit;

namespace ClipForge.Tests;

public sealed class InputOverlayTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("clipforge-overlay-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string BundledPresets()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "plugins", "input-overlay", "presets");
            if (Directory.Exists(candidate))
                return candidate;
        }
        throw new DirectoryNotFoundException("Run scripts\\sync-input-overlay.ps1 first.");
    }

    private InputOverlayPresets Bundled()
    {
        var presets = new InputOverlayPresets(BundledPresets(), Path.Combine(_folder, "mine"));
        presets.Refresh();
        return presets;
    }

    private static string Layout(int version = 508, string elements = """{"type":1,"pos":[5,6],"mapping":[1,2,30,40],"code":70}""") =>
        $$"""{"overlay_width":100,"overlay_height":50,"version":{{version}},"elements":[{{elements}}]}""";

    /// <summary>Just the header: that's all the catalog reads.</summary>
    private static byte[] PngHeader(int width, int height)
    {
        var bytes = new byte[24];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bytes, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        return bytes;
    }

    [Fact]
    public void Every_bundled_layout_becomes_a_preset_with_an_image()
    {
        var presets = Bundled();
        var layouts = Directory.GetFiles(BundledPresets(), "*.json", SearchOption.AllDirectories);

        Assert.Equal(layouts.Length, presets.All.Count);
        Assert.True(layouts.Length >= 60);
        Assert.Equal(presets.All.Count, presets.All.Select(p => p.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Count());
        Assert.All(presets.All, p =>
        {
            var required = p.Layout.RequiredImageSize;
            Assert.All(p.Images, i => Assert.True(i.Width >= required.Width && i.Height >= required.Height, $"{p.Id}: {i.FileName}"));
            Assert.DoesNotContain(p.Images, i => i.FileName.Contains("preview", StringComparison.OrdinalIgnoreCase));
            Assert.True(p.Layout.UsesKeyboard || p.Layout.UsesMouse || p.Layout.UsesGamepad, p.Id);
        });
    }

    [Theory]
    [InlineData("bundled/wasd/wasd-full.json", "wasd.png")]
    [InlineData("bundled/wasd/wasd-plus-arrow-keys.json", "wasd-plus-arrow-keys.png")]
    [InlineData("bundled/inphic/IN10.json", "IN10-black.fw.png")]
    [InlineData("bundled/gameboy-pixel/overlay-color.json", "gameboy-color.png")]
    [InlineData("bundled/xbox-controller/xbox-controller.json", "xbox-controller.png")]
    [InlineData("bundled/mouse/mouse-dot.json", "mouse.png")]
    public void The_best_matching_image_comes_first(string id, string image) =>
        Assert.Equal(image, Bundled().Find(id)!.Images[0].FileName);

    [Fact]
    public void A_layout_keeps_the_numbers_from_the_file()
    {
        var layout = InputOverlayLayout.Parse(Layout());

        Assert.Equal((100, 50), (layout.Width, layout.Height));
        Assert.Equal(new OverlayElement(OverlayElementType.Key, 5, 6, 1, 2, 30, 40, Code: 70), Assert.Single(layout.Elements));
    }

    [Theory]
    [InlineData(1, 0x11, 70)] // W
    [InlineData(1, 0xE048, 107)] // arrow up
    [InlineData(1, 0xE030, 0)] // volume key: not read, so it must not light up another key
    public void Old_layouts_get_their_key_codes_converted(int type, int old, int expected)
    {
        var layout = InputOverlayLayout.Parse(Layout(507, $$"""{"type":{{type}},"pos":[0,0],"mapping":[0,0,1,1],"code":{{old}}}"""));
        Assert.Equal(expected, layout.Elements[0].Code);
    }

    [Fact]
    public void The_hitbox_preset_uses_plain_controller_buttons()
    {
        // It's marked as a current layout but still has codes from an older version of the plugin.
        var buttons = Bundled().Find("bundled/hitbox/hitbox.json")!.Layout.Elements.Where(e => e.Type == OverlayElementType.GamepadButton);
        Assert.All(buttons, b => Assert.InRange(b.Code, 0, 14));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"elements":[]}""")]
    [InlineData("""{"overlay_width":100,"overlay_height":50,"elements":[]}""")]
    [InlineData("""{"overlay_width":99999999,"overlay_height":50,"elements":[{"type":0,"pos":[0,0],"mapping":[0,0,1,1]}]}""")]
    [InlineData("""{"overlay_width":100,"overlay_height":50,"elements":[{"type":0,"pos":["a",0],"mapping":[0,0,1,1]}]}""")]
    public void Broken_layouts_are_rejected(string json) =>
        Assert.Throws<FormatException>(() => InputOverlayLayout.Parse(json));

    [Fact]
    public void Adding_a_preset_copies_both_files_and_keeps_an_earlier_one()
    {
        var layout = Path.Combine(_folder, "my pad.json");
        var image = Path.Combine(_folder, "whatever.png");
        File.WriteAllText(layout, Layout());
        File.WriteAllBytes(image, PngHeader(64, 64));
        var presets = new InputOverlayPresets(Path.Combine(_folder, "none"), Path.Combine(_folder, "mine"));

        var first = presets.Add(layout, image);
        var second = presets.Add(layout, image);

        Assert.Equal("mine/my pad/my pad.json", first.Id);
        Assert.Equal("mine/my pad 2/my pad.json", second.Id);
        Assert.True(first.IsMine);
        Assert.Equal(2, presets.All.Count);
        Assert.Equal("my pad.png", first.Images[0].FileName);
    }

    [Fact]
    public void Adding_an_image_that_is_too_small_fails_without_copying()
    {
        var layout = Path.Combine(_folder, "pad.json");
        var image = Path.Combine(_folder, "pad.png");
        File.WriteAllText(layout, Layout());
        File.WriteAllBytes(image, PngHeader(10, 10));
        var presets = new InputOverlayPresets(Path.Combine(_folder, "none"), Path.Combine(_folder, "mine"));

        Assert.Throws<FormatException>(() => presets.Add(layout, image));
        Assert.False(Directory.Exists(presets.UserDirectory));
    }

    [Theory]
    [InlineData("../../../windows/win.ini")]
    [InlineData("bundled/../../secret.json")]
    [InlineData("C:/Windows/win.ini")]
    public void A_preset_outside_the_folders_is_never_sent_to_the_engine(string preset)
    {
        var plugins = new PluginSettings { InputOverlays = [new InputOverlaySettings { Id = "a", Preset = preset }] };
        Assert.Empty(EngineCommands.InputOverlays(plugins, Bundled())["overlays"]!.AsArray());
    }

    [Fact]
    public void An_image_name_outside_the_folder_falls_back_to_the_presets_own_image()
    {
        var plugins = new PluginSettings
        {
            InputOverlays = [new InputOverlaySettings { Id = "a", Preset = "bundled/wasd/wasd-full.json", Image = @"..\..\..\other.png" }],
        };
        var sent = EngineCommands.InputOverlays(plugins, Bundled())["overlays"]![0]!;
        Assert.EndsWith(@"\wasd\wasd.png", sent["image"]!.GetValue<string>());
    }

    [Fact]
    public void The_engine_gets_turned_on_overlays_only()
    {
        var on = new InputOverlaySettings { Id = "on", Preset = "bundled/mouse/mouse-dot.json", Show = InputOverlayShow.Always, MouseSensitivity = 5 };
        var plugins = new PluginSettings { InputOverlays = [on with { Id = "off", Enabled = false }, on] };

        var sent = Assert.Single(EngineCommands.InputOverlays(plugins, Bundled())["overlays"]!.AsArray())!;

        Assert.Equal("on", sent["id"]!.GetValue<string>());
        Assert.True(sent["always"]!.GetValue<bool>());
        Assert.False(sent["usesGamepad"]!.GetValue<bool>());
        Assert.Equal(50, sent["mouseCounts"]!.GetValue<int>());
        Assert.Equal(8, sent["elements"]!.AsArray().Count);
    }

    [Fact]
    public void The_engine_gets_the_controller_and_how_to_read_it()
    {
        var pad = new InputOverlaySettings { Id = "pad", Preset = "bundled/xbox-controller/xbox-controller.json", Controller = "XInput controller 2" };
        string Sent(ControllerInputMode mode) =>
            EngineCommands.InputOverlays(new PluginSettings { InputOverlays = [pad with { ControllerMode = mode }] }, Bundled())["overlays"]![0]!["padMode"]!.GetValue<string>();

        Assert.Equal(["automatic", "xinput", "directinput"], Enum.GetValues<ControllerInputMode>().Select(Sent));
        Assert.Equal(ControllerInputMode.Automatic, pad.ControllerMode); // what overlays saved before the choice existed get
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    [InlineData(0, 0)]
    public void Sizing_up_and_back_down_ends_where_it_began(int column, int row)
    {
        const double aspect = 16.0 / 9;
        var start = new OverlayPlacement(0.5, 0.5, 0.2).SnapTo(column, row, 2.0, aspect);

        var big = start.Resize(0.6, 2.0, aspect);
        var back = big.Resize(0.2, 2.0, aspect);

        Assert.Equal(0.6, big.Height, 9);
        Assert.Equal(start.CenterX, back.CenterX, 9);
        Assert.Equal(start.CenterY, back.CenterY, 9);
        Assert.Equal(EdgeGap(start, column, 2.0, aspect), EdgeGap(big, column, 2.0, aspect), 9);

        static double EdgeGap(OverlayPlacement p, int column, double overlay, double picture) =>
            column == 0 ? p.CenterX : column < 0 ? p.CenterX - p.WidthFor(overlay, picture) / 2 : 1 - p.CenterX - p.WidthFor(overlay, picture) / 2;
    }

    [Theory]
    [InlineData(-1, -1)]
    [InlineData(1, -1)]
    [InlineData(-1, 1)]
    [InlineData(1, 1)]
    public void Dragging_a_corner_leaves_the_opposite_one_alone(int column, int row)
    {
        const double aspect = 16.0 / 9;
        var start = new OverlayPlacement(0.5, 0.5, 0.2);
        (double X, double Y) Opposite(OverlayPlacement p) => (p.CenterX - column * p.WidthFor(2.0, aspect) / 2, p.CenterY - row * p.Height / 2);

        foreach (var distance in new[] { 0.05, -0.05, 5, -5 }) // the last two go past the picture's edge and past the smallest size
        {
            var dragged = start.DragCorner(column, row, column * distance, row * distance, 2.0, aspect);
            Assert.Equal(distance > 0, dragged.Height > start.Height);
            Assert.Equal(Opposite(start).X, Opposite(dragged).X, 9);
            Assert.Equal(Opposite(start).Y, Opposite(dragged).Y, 9);
            Assert.Equal(dragged, dragged.KeepInside(2.0, aspect));
        }
    }

    [Fact]
    public void Overlay_and_preview_changes_touch_neither_replay_nor_capture()
    {
        var before = new AppSettings();
        var after = before with
        {
            Preview = new PreviewSettings { Mode = PreviewMode.Full },
            Plugins = new PluginSettings { InputOverlays = [new InputOverlaySettings { Preset = "x" }] },
        };
        Assert.False(EngineCommands.NeedsPipelineRestart(before, after));
        Assert.False(EngineCommands.NeedsConfigure(before, after));
        Assert.True(EngineCommands.NeedsConfigure(before, before with { Capture = before.Capture with { CaptureCursor = !before.Capture.CaptureCursor } }));
    }

    [Fact]
    public void Settings_survive_a_round_trip_and_bad_values_are_fixed()
    {
        var overlay = new InputOverlaySettings { Id = "same", Preset = "p", CenterX = double.NaN, CenterY = 7, Height = 0, Opacity = -1, MouseSensitivity = 99, Show = (InputOverlayShow)9, ControllerMode = (ControllerInputMode)9 };
        var input = new AppSettings
        {
            Preview = new PreviewSettings { Mode = (PreviewMode)42 },
            Plugins = new PluginSettings { InputOverlays = [overlay, overlay, overlay with { Preset = "" }, overlay, overlay, overlay] },
        };

        var (settings, _) = SettingsValidator.Validate(input);
        var overlays = settings.Plugins.InputOverlays;

        Assert.Equal(PreviewMode.Half, settings.Preview.Mode);
        Assert.Equal(PluginSettings.MaxInputOverlays, overlays.Count);
        Assert.Equal(overlays.Count, overlays.Select(o => o.Id).Distinct().Count());
        Assert.All(overlays, o =>
        {
            Assert.True(double.IsFinite(o.CenterX));
            Assert.Equal(1, o.CenterY);
            Assert.Equal(OverlayPlacement.MinHeight, o.Height);
            Assert.Equal(ControllerInputMode.Automatic, o.ControllerMode);
            Assert.Equal(0.1, o.Opacity);
            Assert.Equal(10, o.MouseSensitivity);
            Assert.Equal(InputOverlayShow.InGames, o.Show);
        });

        var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings, SettingsStore.JsonOptions), SettingsStore.JsonOptions)!;
        Assert.Equal(settings.Plugins, copy.Plugins);
        Assert.Equal(settings.Preview, copy.Preview);
    }

    [Theory]
    [InlineData(2.0, 16.0 / 9)]
    [InlineData(0.5, 16.0 / 9)]
    [InlineData(12.0, 4.0 / 3)]
    [InlineData(1.0, 9.0 / 16)]
    public void Placement_stays_inside_the_picture(double overlayAspect, double pictureAspect)
    {
        foreach (var start in new[] { new OverlayPlacement(-3, 9, 5), new OverlayPlacement(1, 1, 0.3), new OverlayPlacement(0.5, 0.5, 0.001) })
        {
            var placed = start.KeepInside(overlayAspect, pictureAspect);
            var halfWidth = placed.WidthFor(overlayAspect, pictureAspect) / 2;
            Assert.InRange(placed.CenterX - halfWidth, -1e-9, 1);
            Assert.InRange(placed.CenterX + halfWidth, 0, 1 + 1e-9);
            Assert.InRange(placed.CenterY - placed.Height / 2, -1e-9, 1);
            Assert.InRange(placed.CenterY + placed.Height / 2, 0, 1 + 1e-9);
            Assert.Equal(placed, placed.KeepInside(overlayAspect, pictureAspect));
        }
    }

    [Fact]
    public void Corners_keep_the_same_gap_in_pixels_on_both_sides()
    {
        const double aspect = 16.0 / 9;
        var corner = new OverlayPlacement(0.5, 0.5, 0.2).SnapTo(-1, 1, 2.0, aspect);
        var left = (corner.CenterX - corner.WidthFor(2.0, aspect) / 2) * 1920;
        var bottom = (1 - corner.CenterY - corner.Height / 2) * 1080;
        Assert.Equal(left, bottom, 6);
        Assert.Equal(0.5, new OverlayPlacement(0.1, 0.1, 0.2).SnapTo(0, 0, 2.0, aspect).CenterX);
    }

    [Fact]
    public void Preview_info_is_read_from_the_engines_reply()
    {
        var reply = new JsonObject
        {
            ["width"] = 960L, ["height"] = 540L, ["fps"] = 30L, ["adapterLuidLow"] = 0xFFFF0001L, ["adapterLuidHigh"] = 1L, ["mapping"] = "m", ["frameEvent"] = "e",
            ["textures"] = new JsonArray(new JsonObject { ["handle"] = 3221227842L }, new JsonObject { ["handle"] = 2L }, new JsonObject { ["handle"] = 3L }),
        };

        var info = PreviewStreamInfo.From(reply)!;

        Assert.Equal(0x1FFFF0001, info.AdapterLuid);
        Assert.Equal(3221227842u, info.TextureHandles[0]);
        Assert.Equal((12L, 2), PreviewStreamInfo.ReadPublished((12L << 2) | 2));
        reply.Remove("mapping");
        Assert.Null(PreviewStreamInfo.From(reply));
    }

    [Theory]
    [InlineData(PreviewMode.Full, 1)]
    [InlineData(PreviewMode.Half, 2)]
    [InlineData(PreviewMode.Quarter, 4)]
    public void Preview_modes_divide_size_and_frame_rate(PreviewMode mode, int divisor) =>
        Assert.Equal(divisor, PreviewStreamInfo.Request(mode)["divisor"]!.GetValue<int>());
}
