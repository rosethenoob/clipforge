using System.Text.Json.Nodes;
using ClipForge.Core.Editing;
using ClipForge.Core.Plugins;
using ClipForge.Core.Replay;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Engine;

/// <summary>
/// Maps <see cref="AppSettings"/> to engine protocol arguments (see
/// engine/src/engine.cpp parse* functions for the receiving side). Pure, so
/// the wire format is unit-tested without starting the engine.
/// </summary>
public static class EngineCommands
{
    /// <summary>Records a plain test picture instead of the game or the screen. For automated checks of the app only.</summary>
    public static bool UseTestPicture { get; set; }

    public static JsonObject Video(VideoSettings video) => new()
    {
        // Canvas defaults to the output size; sources are scaled to fit it.
        ["baseWidth"] = video.BaseWidth > 0 ? video.BaseWidth : video.OutputWidth,
        ["baseHeight"] = video.BaseHeight > 0 ? video.BaseHeight : video.OutputHeight,
        ["outputWidth"] = video.OutputWidth,
        ["outputHeight"] = video.OutputHeight,
        ["fps"] = video.Fps,
        ["adapter"] = video.AdapterIndex,
    };

    /// <summary>
    /// The capture settings to send while the Windows Graphics Capture fallback is on. Every configure
    /// has to keep it: sending the saved Auto again would go back to the method that showed no picture,
    /// and clips would record black for the rest of the session.
    /// </summary>
    public static CaptureSettings SessionCapture(CaptureSettings saved, bool fallbackApplied) =>
        fallbackApplied && saved.Method == AutoCaptureMethod ? saved with { Method = WindowsGraphicsCaptureMethod } : saved;

    // OBS's monitor_capture "method" values.
    private const int AutoCaptureMethod = 0;
    private const int WindowsGraphicsCaptureMethod = 2;

    public static JsonObject Capture(CaptureSettings capture) => new()
    {
        ["mode"] = UseTestPicture ? "test" : capture.Source switch
        {
            CaptureSource.Game => "game",
            CaptureSource.Window => "window",
            _ => "monitor",
        },
        ["monitorId"] = capture.MonitorId,
        ["window"] = capture.WindowSpec,
        ["captureCursor"] = capture.CaptureCursor,
        ["antiCheatHook"] = capture.AntiCheatCompatibleHook,
        ["fallbackToMonitor"] = capture.FallbackToMonitor,
        ["method"] = capture.Method,
    };

    public static JsonObject Audio(AudioSettings audio) => new()
    {
        ["desktop"] = Device(audio.Desktop),
        ["microphone"] = Device(audio.Microphone),
        ["gameAudioMode"] = audio.GameAudioMode switch
        {
            GameAudioMode.Process => "process",
            GameAudioMode.Split => "split",
            _ => "device",
        },
        // Full-session recordings are written by the engine, so it needs the names; clips get theirs when they're cut.
        ["trackNames"] = new JsonArray(SoundTracks.RecordingTitles(audio, gameAlone: true)
            .Select(name => (JsonNode)new JsonObject { ["name"] = name }).ToArray()),
        ["applications"] = new JsonArray(audio.ApplicationWindowSpecs
            .Take(AudioSettings.MaxApplications)
            .Select(spec => (JsonNode)new JsonObject { ["window"] = spec, ["volume"] = audio.VolumeFor(spec) })
            .ToArray()),
    };

    /// <summary>
    /// win-capture window spec ("title:class:exe") that matches a process by
    /// executable name. ':' and '#' are escaped the way libobs expects
    /// (libobs/util/windows/window-helpers.c encode_dstr).
    /// </summary>
    public static string WindowSpecForExecutable(string executable, string title = "", string windowClass = "")
    {
        static string Encode(string value) => value.Replace("#", "#22").Replace(":", "#3A");
        return $"{Encode(title)}:{Encode(windowClass)}:{Encode(executable)}";
    }

    public static JsonObject Encoder(EncoderSettings encoder) => new()
    {
        ["id"] = encoder.EncoderId,
        ["rateControl"] = encoder.RateControl.ToString().ToUpperInvariant(),
        ["bitrateKbps"] = encoder.BitrateKbps,
        ["cqp"] = encoder.Cqp,
        ["preset"] = encoder.Preset,
        ["audioBitrateKbps"] = encoder.AudioBitrateKbps,
    };

    public static JsonObject Configure(AppSettings settings) => new()
    {
        ["video"] = Video(settings.Video),
        ["capture"] = Capture(settings.Capture),
        ["audio"] = Audio(settings.Audio),
        ["encoder"] = Encoder(settings.Encoder),
    };

    /// <summary>Mouse counts per 1/60 s that move the overlay's dot to the edge, at sensitivity 1.</summary>
    private const int MouseCountsAtLowestSensitivity = 250;

    /// <summary>
    /// Every turned-on overlay whose preset is still there. The elements travel with each message because the
    /// engine doesn't read layout files; "pictureKey" tells it when they really changed.
    /// </summary>
    public static JsonObject InputOverlays(PluginSettings plugins, InputOverlayPresets presets)
    {
        var overlays = new JsonArray();
        foreach (var overlay in plugins.InputOverlays)
        {
            if (!overlay.Enabled || presets.Find(overlay.Preset) is not { } preset)
                continue;
            var image = preset.ImageFor(overlay.Image);
            overlays.Add(new JsonObject
            {
                ["id"] = overlay.Id,
                // File times are part of the key, so an image edited in a paint program shows up after a refresh.
                ["pictureKey"] = $"{preset.Id}|{File.GetLastWriteTimeUtc(preset.LayoutPath).Ticks}|{image.FileName}|{File.GetLastWriteTimeUtc(image.Path).Ticks}",
                ["image"] = image.Path,
                ["width"] = preset.Layout.Width,
                ["height"] = preset.Layout.Height,
                ["elements"] = new JsonArray(preset.Layout.Elements.Select(e => (JsonNode)Element(e)).ToArray()),
                ["centerX"] = overlay.CenterX,
                ["centerY"] = overlay.CenterY,
                ["heightFraction"] = overlay.Height,
                ["opacity"] = overlay.Opacity,
                ["sharpPixels"] = preset.Layout.IsPixelArt,
                ["usesGamepad"] = preset.Layout.UsesGamepad,
                ["always"] = overlay.Show == InputOverlayShow.Always,
                ["controller"] = overlay.Controller,
                ["padMode"] = PadMode(overlay.ControllerMode),
                ["mouseCounts"] = MouseCountsAtLowestSensitivity / overlay.MouseSensitivity,
            });
        }
        return new JsonObject { ["overlays"] = overlays };
    }

    /// <summary>The engine's name for a mode, also for its listGamepads command.</summary>
    public static string PadMode(ControllerInputMode mode) => mode switch
    {
        ControllerInputMode.XInput => "xinput",
        ControllerInputMode.DirectInput => "directinput",
        _ => "automatic",
    };

    private static JsonObject Element(OverlayElement element) => new()
    {
        ["type"] = (int)element.Type,
        ["x"] = element.X,
        ["y"] = element.Y,
        ["u"] = element.U,
        ["v"] = element.V,
        ["w"] = element.Width,
        ["h"] = element.Height,
        ["code"] = element.Code,
        ["side"] = element.Side,
        ["radius"] = element.Radius,
        ["direction"] = element.Direction,
        ["triggerIsButton"] = element.TriggerIsButton,
        ["mouseArrow"] = element.MouseArrow,
    };

    public static JsonObject StartReplay(AppSettings settings, string cacheDirectory) => new()
    {
        ["maxSeconds"] = ReplayMath.BufferSeconds(settings),
        ["maxMegabytes"] = settings.Replay.MaxBufferMegabytes,
        ["cacheDirectory"] = cacheDirectory,
    };

    /// <summary>
    /// False when only things outside "configure" changed. Configuring again is harmless for the replay
    /// buffer but reconnects the audio devices, which shouldn't happen because an overlay moved.
    /// </summary>
    public static bool NeedsConfigure(AppSettings before, AppSettings after) =>
        before.Video != after.Video || before.Capture != after.Capture || before.Audio != after.Audio || before.Encoder != after.Encoder;

    /// <summary>True when the change requires restarting the replay buffer (video reset or new encoder).</summary>
    public static bool NeedsPipelineRestart(AppSettings before, AppSettings after) =>
        before.Video != after.Video || !SameEncoder(before.Encoder, after.Encoder) ||
        ReplayMath.AudioTrackCount(before.Audio) != ReplayMath.AudioTrackCount(after.Audio) ||
        ReplayMath.BufferSeconds(before) != ReplayMath.BufferSeconds(after) ||
        before.Replay.MaxBufferMegabytes != after.Replay.MaxBufferMegabytes;

    // The preset label alone is UI state; only real encoder values matter.
    private static bool SameEncoder(EncoderSettings a, EncoderSettings b) =>
        a with { QualityPreset = QualityPreset.Custom } == b with { QualityPreset = QualityPreset.Custom };

    private static JsonObject Device(AudioDeviceSettings device) => new()
    {
        ["enabled"] = device.Enabled,
        ["deviceId"] = device.DeviceId,
        ["volume"] = device.Volume,
        ["muted"] = device.Muted,
        ["noiseSuppression"] = device.NoiseSuppression,
        ["noiseGate"] = device.NoiseGate,
    };
}
