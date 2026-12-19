using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using ClipForge.App.Editor;
using ClipForge.App.ViewModels;
using ClipForge.Core.Editing;

namespace ClipForge.App.Services;

/// <summary>Editor scenes that can run alone: blurs and separate sounds.</summary>
internal static partial class UiSnapshots
{
    private static async Task BlurPartsAsync(SceneContext scene)
    {
        var editor = scene.ViewModel.Editor;
        scene.ViewModel.CurrentPage = Page.Clips;
        await scene.ViewModel.Library.RefreshAsync().ConfigureAwait(true);
        // The test pattern with the most detail, so it's plain to see what a blur does to it.
        editor.Load(scene.ViewModel.Library.Items.Where(i => i.IsVideo && !i.IsMissing).OrderByDescending(i => i.Record.SizeBytes).First().Record);
        scene.ViewModel.CurrentPage = Page.Editor;
        editor.Seek(2 * Ticks.PerSecond);
        editor.ToggleBlurToolCommand.Execute(null);
        await scene.SnapAsync("40a-Blur-tool").ConfigureAwait(true);

        editor.AddBlurAt(new OverlayRect(0.3, 0.25, 0.3, 0.4));
        scene.Check("the tool turns itself off after one blur", !editor.IsDrawingBlur && editor.HasSelectedBlur);
        scene.Check("a new blur covers the whole clip", !editor.BlurIsTrimmed && editor.TrackRows.Single(r => r.Kind == TrackKind.Blur).Blurs.Single() is { Start: 0 } bar && bar.End == editor.Timeline.Duration);
        await scene.SnapAsync("40b-Blur-pixelate").ConfigureAwait(true);

        editor.BlurStyle = BlurStyle.Blur;
        editor.BlurShape = BlurShape.Oval;
        await scene.SnapAsync("40c-Blur-soft-oval").ConfigureAwait(true);

        // A second one that moves, and is only there for part of the clip.
        editor.DuplicateCommand.Execute(null);
        editor.BlurStyle = BlurStyle.Solid;
        editor.KeyX.ToggleCommand.Execute(null);
        editor.Seek(4 * Ticks.PerSecond);
        editor.BlurX = 60;
        editor.Seek(Ticks.PerSecond);
        editor.BlurStartHereCommand.Execute(null);
        editor.Seek(5 * Ticks.PerSecond);
        editor.BlurEndHereCommand.Execute(null);
        editor.Seek(3 * Ticks.PerSecond);
        scene.Check("halfway between two keyframes it's halfway", editor.BlurX is > 35 and < 58);
        scene.Check("two blurs at once get two rows", editor.TrackRows.Count(r => r.Kind == TrackKind.Blur) == 2);
        scene.Check("arrows step through its keyframes", StepTo(editor, 1) == 4 * Ticks.PerSecond && StepTo(editor, -1) == 2 * Ticks.PerSecond);
        editor.Seek(3 * Ticks.PerSecond);
        await scene.SnapAsync("40d-Blur-solid-moving").ConfigureAwait(true);

        editor.SetShapeCommand.Execute(CanvasShape.Vertical);
        editor.SetFillCommand.Execute(FrameFill.Blur);
        await scene.SnapAsync("40e-Blur-vertical").ConfigureAwait(true);

        editor.InspectorTab = InspectorTab.Export;
        await editor.ExportCommand.ExecuteAsync(null).ConfigureAwait(true);
        scene.Check("the export finishes: " + editor.Message, editor.Message.StartsWith("Exported", StringComparison.Ordinal));
        await scene.SnapAsync("40f-Blur-exported").ConfigureAwait(true);

        editor.DeleteCommand.Execute(null);
        scene.Check("delete removes only the selected blur", editor.Timeline.Clips is [{ Blurs.Count: 1 }]);
        editor.CloseProjectCommand.Execute(null);
    }

    private static async Task SeparateSoundsAsync(SceneContext scene)
    {
        var editor = scene.ViewModel.Editor;
        scene.ViewModel.CurrentPage = Page.Clips;
        await scene.ViewModel.Library.RefreshAsync().ConfigureAwait(true);
        // The seeded clip with named tracks: Game, Microphone, Spotify, and a Discord that never made a sound.
        editor.Load(scene.ViewModel.Library.Items.First(i => i.IsVideo && !i.IsMissing && i.Record.FilePath.Contains("21-14-03", StringComparison.Ordinal)).Record);
        scene.ViewModel.CurrentPage = Page.Editor;
        scene.Check("separate rows appear", await SceneContext.UntilAsync(() => editor.TrackRows.Count(r => r.SoundRole is not null) > 1).ConfigureAwait(true));
        var rows = editor.TrackRows.Where(r => r.SoundRole is not null).ToList();
        scene.Check("rows without the silent app: " + string.Join(", ", rows.Select(r => r.Name)), rows.Select(r => r.Name).SequenceEqual(["Game", "Mic", "Spotify"]));
        editor.SelectedIds = [editor.Timeline.Clips[0].Id];
        scene.Check("the panel lists the same sounds", editor.ClipSounds.Select(s => s.Name).SequenceEqual(rows.Select(r => r.Name)));
        await scene.SnapAsync("41a-Sound-rows").ConfigureAwait(true);

        editor.ClipSounds[1].Volume = 40;
        editor.ClipSounds[0].FadeIn = 5;
        editor.ToggleTrackMuteCommand.Execute(rows[2].Key);
        editor.Seek(8 * Ticks.PerSecond);
        ScrollIntoView(scene.Window, "Mic");
        await scene.SnapAsync("41b-Sound-levels").ConfigureAwait(true);

        var player = FindChildren<System.Windows.Controls.MediaElement>(scene.Window).First(p => p.Name == "Player");
        editor.PlayPause();
        scene.Check("the picture's own sound goes quiet once the separate files are ready", await SceneContext.UntilAsync(() => player.Volume == 0).ConfigureAwait(true));
        await Task.Delay(1500).ConfigureAwait(true);
        scene.Check($"it plays on from where the playhead was: {Ticks.ToSeconds(editor.Playhead):0.0} s", editor.IsPlaying && editor.Playhead is > 8 * Ticks.PerSecond and < 13 * Ticks.PerSecond);
        editor.PlayPause();

        editor.ToggleTrackLockCommand.Execute(rows[1].Key);
        editor.ClipSounds[1].Volume = 150;
        scene.Check("a locked sound keeps its level", Math.Abs(SoundTracks.GainOf(editor.Timeline.Clips[0], 2) - 0.4) < 1e-9 && Math.Abs(editor.ClipSounds[1].Volume - 40) < 1e-6);
        editor.ToggleTrackLockCommand.Execute(rows[1].Key);

        // The same edit, with a blur, in the light theme and in the simple layout.
        var appearance = scene.ViewModel.Settings.Appearance;
        void UseTheme(string id) => appearance.PickCommand.Execute(appearance.Groups.SelectMany(g => g.Cards).First(c => c.Theme.Id == id));
        editor.AddBlurAt(new OverlayRect(0.6, 0.5, 0.25, 0.4));
        UseTheme("light");
        await Task.Delay(700).ConfigureAwait(true);
        await scene.SnapAsync("41f-Light-blur-and-sound").ConfigureAwait(true);
        UseTheme(Core.Appearance.Theme.DarkId);
        foreach (var simple in new[] { true, false })
        {
            scene.ViewModel.Settings.SimpleLayout = simple;
            await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
            await Task.Delay(500).ConfigureAwait(true);
            if (simple)
                await scene.SnapAsync("41g-Simple-blur-and-sound").ConfigureAwait(true);
        }
        editor.DeleteCommand.Execute(null);
        editor.SelectedIds = [editor.Timeline.Clips[0].Id];

        editor.InspectorTab = InspectorTab.Export;
        editor.ExportSound = 1;
        await scene.SnapAsync("41c-Sound-export").ConfigureAwait(true);
        await editor.ExportCommand.ExecuteAsync(null).ConfigureAwait(true);
        var titles = editor.ExportedFile is { } file && scene.Services.Media is { } media ? (await media.ProbeAsync(file).ConfigureAwait(true)).AudioTitles : [];
        scene.Check($"a separate export has the mix and what's heard: {string.Join(", ", titles)}; {editor.Message}", titles.SequenceEqual(["Everything", "Game", "Mic"]));
        editor.ExportSound = 0;

        editor.InspectorTab = InspectorTab.Clip;
        editor.ToggleSplitSoundCommand.Execute(null);
        scene.Check("joined sound is one row", editor.TrackRows.Count(r => r.Kind == TrackKind.Audio) == 1 && editor.ClipSounds is [{ HasVolume: false }]);
        await scene.SnapAsync("41d-Sound-joined").ConfigureAwait(true);
        editor.ToggleSplitSoundCommand.Execute(null);

        editor.DetachAudioCommand.Execute(null);
        scene.Check("each sound moves to its own track: " + string.Join(", ", editor.Timeline.AudioLanes.Select(l => l.Name)), editor.Timeline.AudioLanes.Count == 3);
        await scene.SnapAsync("41e-Sound-detached").ConfigureAwait(true);
        editor.CloseProjectCommand.Execute(null);

        scene.ViewModel.CurrentPage = Page.Settings;
        await Task.Delay(1000).ConfigureAwait(true);
        ScrollIntoView(scene.Window, "Audio");
        await scene.SnapAsync("41h-Settings-audio").ConfigureAwait(true);
        // The meters' zones: -3 dB reaches red, -30 dB stays green.
        ScrollIntoView(scene.Window, "Microphone");
        // Set on the bars themselves: the engine's level updates would overwrite the view model's values.
        var meters = FindChildren<System.Windows.Controls.ProgressBar>(scene.Window)
            .Where(b => b.Style == (System.Windows.Style)System.Windows.Application.Current.FindResource("LevelMeter")).ToList();
        scene.Check("two level meters on the page", meters.Count == 2);
        if (meters.Count == 2)
        {
            meters[0].Value = 57.0 / 60;
            meters[1].Value = 30.0 / 60;
        }
        await scene.SnapAsync("41i-Settings-meters").ConfigureAwait(true);

        // The file name pattern: a live example, and the note for a token ClipForge doesn't know.
        var settings = scene.ViewModel.Settings;
        ScrollIntoView(scene.Window, "Save clips to");
        settings.ClipNamePattern = "{date} {game} {length} {oops}";
        scene.Check("an unknown token is pointed out", settings.ClipNameProblem.Contains("{oops}"));
        await scene.SnapAsync("41j-Settings-file-names").ConfigureAwait(true);
        settings.ClipNamePattern = "{date} {game} {length}";
        settings.BookmarkNamePattern = "{kind} {game} {length}";
        scene.Check("the example follows the pattern", settings.ClipNamePreview.EndsWith(" 30s.mp4") && settings.ClipNameProblem.Length == 0 && settings.BookmarkNamePreview.StartsWith("Preview: bookmark "));
        settings.RevertCommand.Execute(null);

        // The overlay's look: a dragged position, a bigger size, a see-through plate and its own colors.
        ScrollIntoView(scene.Window, "Show the overlay");
        settings.SetOverlayPosition(0.3, 0.7);
        settings.OverlayScale = 2.0;
        settings.OverlayOpacity = 0.6;
        settings.OverlayBackgroundHex = "#0F1C3A";
        settings.OverlayTextHex = "ffd84a"; // no #, lowercase: still read
        scene.Check("a dragged position is kept apart from the corner", settings.OverlayLook is { PositionX: 0.3, PositionY: 0.7 });
        scene.Check("and Position says Custom", settings.OverlayPosition.Corner is null && settings.OverlayPosition.Label == "Custom");
        settings.OverlayPosition = settings.OverlayPositions[0];
        scene.Check("picking a corner in Position moves it back to the corner", settings.OverlayLook is { PositionX: null, Corner: Core.Settings.OverlayCorner.TopLeft });
        settings.OverlayPosition = settings.OverlayPositions[^1];
        scene.Check("picking Custom keeps it where it was", settings.OverlayLook.PositionX is not null);
        settings.SetOverlayPosition(0.3, 0.7);
        settings.OverlayCorner = settings.OverlayCorner == Core.Settings.OverlayCorner.TopLeft ? Core.Settings.OverlayCorner.BottomRight : Core.Settings.OverlayCorner.TopLeft;
        scene.Check("picking a corner drops the dragged position", settings.OverlayLook is { PositionX: null, PositionY: null });

        // The real overlay follows the page before Save, and goes back with Undo changes.
        var overlayWindow = Application.Current.Windows.OfType<OverlayWindow>().FirstOrDefault();
        settings.SetOverlayPosition(0.5, 0.5);
        await Task.Delay(300).ConfigureAwait(true);
        var area = SystemParameters.WorkArea;
        var middle = overlayWindow is null ? (0.0, 0.0) : Core.Settings.OverlayLayout.Place(area.Left, area.Top, area.Width, area.Height, overlayWindow.ActualWidth, overlayWindow.ActualHeight, (0.5, 0.5));
        scene.Check("the overlay moves while it's dragged, before Save", overlayWindow is not null
            && Math.Abs(overlayWindow.Left - middle.Item1) < 2 && Math.Abs(overlayWindow.Top - middle.Item2) < 2 && settings.HasUnsavedChanges);
        scene.Check("and nothing is saved", scene.Services.GlobalSettings.Overlay.PositionX is not 0.5);
        settings.OverlayBackgroundHex = "";
        var plate = overlayWindow is null ? null : FindChildren<System.Windows.Controls.Border>(overlayWindow).FirstOrDefault(b => b.Padding.Left == 12)?.Background as SolidColorBrush;
        var themed = Themes.Palette.Color("SurfaceRaised");
        scene.Check($"Theme uses the theme's own panel color ({plate?.Color} vs {themed})", plate is { } p && p.Color.R == themed.R && p.Color.G == themed.G && p.Color.B == themed.B);
        settings.OverlayBackgroundHex = "#12";
        scene.Check("a half-typed color is pointed out", settings.OverlayColorProblem.Length > 0 && settings.OverlayLook.BackgroundColor == "");
        settings.OverlayBackgroundHex = "#0F1C3A";

        // The color wheel: open it, pick, and the hex box follows.
        var wheel = FindChildren<Views.ColorWheelButton>(scene.Window).First(w => w.IsVisible);
        wheel.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(400).ConfigureAwait(true);
        var popup = (wheel.GetType().GetField("_popup", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(wheel) as System.Windows.Controls.Primitives.Popup)!;
        scene.Check("the wheel opens on the current color", popup.IsOpen);
        if (popup.Child is FrameworkElement frame)
            SaveElement(frame, null, System.IO.Path.Combine(scene.Directory, "41n-Color-wheel.png"));
        popup.IsOpen = false;
        ScrollIntoView(scene.Window, "Background color");
        await scene.SnapAsync("41l-Settings-overlay-look").ConfigureAwait(true);

        settings.RevertCommand.Execute(null);
        await Task.Delay(300).ConfigureAwait(true);
        var saved = scene.Services.Settings.Overlay;
        var back = overlayWindow is null ? (0.0, 0.0) : Core.Settings.OverlayLayout.Place(area.Left, area.Top, area.Width, area.Height, overlayWindow.ActualWidth, overlayWindow.ActualHeight, Core.Settings.OverlayLayout.AnchorOf(saved));
        scene.Check("Undo changes puts the overlay back", overlayWindow is not null && Math.Abs(overlayWindow.Left - back.Item1) < 2 && Math.Abs(overlayWindow.Top - back.Item2) < 2);

        // The controller save shortcut. No controller is pressed here: the box times out and keeps what was set.
        ScrollIntoView(scene.Window, "Save clip with a controller");
        settings.ControllerSave = "View+RB";
        await scene.SnapAsync("41k-Settings-controller").ConfigureAwait(true);
        scene.Check("a set controller shortcut shows, with a way to clear it", settings.ControllerSaveText == "View+RB" && settings.HasControllerSave);
        settings.ClearControllerCommand.Execute(null);
        scene.Check("clearing leaves it unset", settings.ControllerSaveText == "Not set" && !settings.HasControllerSave);
        settings.RevertCommand.Execute(null);
    }

    private static long StepTo(EditorViewModel editor, int direction)
    {
        editor.StepKeyframe(direction);
        return editor.Playhead;
    }
}
