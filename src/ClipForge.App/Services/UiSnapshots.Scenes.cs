using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using ClipForge.App.ViewModels;
using ClipForge.App.Views;
using ClipForge.Core.Settings;
using ClipForge.Core.Updates;

namespace ClipForge.App.Services;

/// <summary>
/// Scenes that can also run alone (<c>ui-snapshots.ps1 -Only overlays,unsaved</c>), so one part can be checked in a
/// minute. Each writes its results to &lt;name&gt;-check.txt next to its pictures.
/// </summary>
internal static partial class UiSnapshots
{
    private sealed record SceneContext(Window Window, MainViewModel ViewModel, AppServices Services, string Directory)
    {
        public List<string> Report { get; } = [];

        public void Check(string what, bool passed) => Report.Add($"{(passed ? "ok    " : "FAILED")} {what}");

        /// <summary>Waits for background work (files, waveforms), up to half a minute.</summary>
        public static async Task<bool> UntilAsync(Func<bool> done)
        {
            for (var i = 0; i < 300 && !done(); i++)
                await Task.Delay(100).ConfigureAwait(true);
            return done();
        }

        public Task SnapAsync(string name) => UiSnapshots.SnapAsync(Window, Directory, name);
    }

    private static readonly (string Name, Func<SceneContext, Task> Run)[] Scenes =
    [
        ("overlays", EditOverlaysAsync),
        ("unsaved", LeaveWithChangesAsync),
        ("tags", TagSeveralAsync),
        ("cleanup", AllowCleanupAsync),
        ("typing", KeepTypingAsync),
        ("following", FollowProfileAsync),
        ("bookmarks", BookmarkSessionAsync),
        ("credits", ShowCreditsAsync),
        ("capture", WarnAboutCaptureAsync),
        ("trim", QuickTrimAsync),
        ("reel", SessionSummaryAsync),
        ("themes", EveryThemeAsync),
        ("help", UseHelpAsync),
        ("controllers", ChooseInputModeAsync),
        ("general", ShowGeneralSettingsAsync),
        ("blur", BlurPartsAsync),
        ("sound", SeparateSoundsAsync),
        ("updates", OfferUpdatesAsync),
        ("av1", PlayAv1Async),
        ("flyleaf", PlayFlyleafAsync),
    ];

    private static async Task SnapScenesAsync(Window window, MainViewModel viewModel, string directory, IReadOnlyCollection<string> only)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        foreach (var (name, run) in Scenes.Where(s => only.Count == 0 || only.Contains(s.Name)))
        {
            var context = new SceneContext(window, viewModel, services, directory);
            try
            {
                await run(context).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                context.Report.Add("FAILED: " + ex);
            }
            await File.WriteAllLinesAsync(Path.Combine(directory, name + "-check.txt"), context.Report).ConfigureAwait(true);
        }
    }

    /// <summary>Each way of reading controllers, chosen on a live overlay. Works with and without one plugged in.</summary>
    private static async Task ChooseInputModeAsync(SceneContext scene)
    {
        var overlays = scene.ViewModel.Preview.Overlays;
        scene.ViewModel.CurrentPage = Page.Preview;
        scene.ViewModel.Preview.ShowPlugins = true;
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        overlays.Edit("");
        overlays.StartAddingCommand.Execute(null);
        overlays.PickCommand.Execute(overlays.Presets.First(p => p.Preset.Id == "bundled/xbox-controller/xbox-controller.json"));
        var pad = overlays.Items[^1];
        pad.Show = InputOverlayShow.Always;
        foreach (var mode in new[] { ControllerInputMode.XInput, ControllerInputMode.DirectInput, ControllerInputMode.Automatic })
        {
            pad.Controller = "Some controller";
            pad.ControllerMode = mode;
            await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
            await overlays.RefreshControllersCommand.ExecuteAsync(null).ConfigureAwait(true);
            var saved = scene.Services.GlobalSettings.Plugins.InputOverlays.Single(o => o.Id == pad.Settings.Id);
            scene.Check($"{mode} is saved, and the other mode's controller is forgotten", saved.ControllerMode == mode && saved.Controller.Length == 0);
            scene.Check($"{mode} runs", pad.IsLive && pad.Problem.Length == 0 && scene.Services.Engine.State == Core.Engine.EngineState.Ready);
            scene.Report.Add($"       controllers found: {overlays.Controllers.Count - 1}");
        }
        foreach (var scroller in FindChildren<System.Windows.Controls.ScrollViewer>(FindChild<PreviewView>(scene.Window)!))
            scroller.ScrollToEnd();
        await scene.SnapAsync("25a-Overlays-input-mode").ConfigureAwait(true);
        overlays.RemoveCommand.Execute(pad);
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
    }

    private static async Task ShowGeneralSettingsAsync(SceneContext scene)
    {
        scene.ViewModel.CurrentPage = Page.Home;
        scene.ViewModel.Settings.OpenAt = "General";
        scene.ViewModel.CurrentPage = Page.Settings;
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        await scene.SnapAsync("26a-Settings-general").ConfigureAwait(true);
    }

    /// <summary>The overlay editor through the same methods as the mouse and the keyboard, without moving the real pointer.</summary>
    private static async Task EditOverlaysAsync(SceneContext scene)
    {
        var overlays = scene.ViewModel.Preview.Overlays;
        scene.ViewModel.CurrentPage = Page.Preview;
        scene.ViewModel.Preview.ShowPlugins = true;
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        overlays.Edit("");
        void Add(string preset)
        {
            overlays.StartAddingCommand.Execute(null);
            overlays.PickCommand.Execute(overlays.Presets.First(p => p.Preset.Id == preset));
        }
        Add("bundled/wasd/wasd-full.json");
        Add("bundled/inphic/IN10.json");
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        var view = FindChild<PreviewView>(scene.Window)!;
        var (keyboard, mouse) = (overlays.Items[0], overlays.Items[1]);
        Point Middle(InputOverlayItem item) => new(item.BoxLeft + item.BoxWidth / 2, item.BoxTop + item.BoxHeight / 2);
        void Click(Point at)
        {
            view.Press(at);
            view.Release();
        }
        bool Key(Key key, ModifierKeys modifiers = ModifierKeys.None, bool onPicture = true) => PreviewView.HandleKey(overlays, key, modifiers, onPicture);

        keyboard.SnapTo(-1, 1);
        mouse.SnapTo(1, 1);
        Click(Middle(keyboard));
        scene.Check("a click selects the keyboard", overlays.Selected == keyboard);
        Click(Middle(mouse));
        scene.Check("a click selects the mouse", overlays.Selected == mouse);
        await scene.SnapAsync("20a-Overlays-selected").ConfigureAwait(true);
        Click(new Point(5, 5));
        scene.Check("a click on empty picture deselects", overlays.Selected is null);

        // Sizing up and back down ends where it began, in the corner it sits in.
        Click(Middle(mouse));
        var start = mouse.Settings;
        for (var i = 0; i < 12; i++)
            Key(System.Windows.Input.Key.Add, ModifierKeys.Shift);
        var (right, bottom) = (mouse.BoxLeft + mouse.BoxWidth, mouse.BoxTop + mouse.BoxHeight);
        for (var i = 0; i < 12; i++)
            Key(System.Windows.Input.Key.Subtract, ModifierKeys.Shift);
        scene.Report.Add($"       big one ended at {right:0},{bottom:0}; small one at {mouse.BoxLeft + mouse.BoxWidth:0},{mouse.BoxTop + mouse.BoxHeight:0}");
        scene.Report.Add($"       size {start.Height:0.000} to {mouse.Settings.Height:0.000}, center {start.CenterX:0.000},{start.CenterY:0.000} to {mouse.Settings.CenterX:0.000},{mouse.Settings.CenterY:0.000}");

        // Two on the same spot: the smaller one first, then the one under it.
        view.Press(Middle(mouse));
        var target = Middle(keyboard);
        view.Drag(target);
        view.Release();
        scene.Check("dragging moves it onto the other one", (Middle(mouse) - target).Length < 2);
        Click(Middle(mouse));
        var first = overlays.Selected;
        Click(Middle(mouse));
        scene.Check("clicking the same spot again picks the other one", overlays.Selected is not null && overlays.Selected != first);
        await scene.SnapAsync("20b-Overlays-overlapping").ConfigureAwait(true);

        var count = overlays.Items.Count;
        Key(System.Windows.Input.Key.C, ModifierKeys.Control);
        Key(System.Windows.Input.Key.V, ModifierKeys.Control);
        scene.Check("copy and paste adds one", overlays.Items.Count == count + 1);
        Key(System.Windows.Input.Key.D, ModifierKeys.Control);
        scene.Check("duplicate adds one", overlays.Items.Count == count + 2);
        scene.Check("the limit of 4 holds", !Key(System.Windows.Input.Key.V, ModifierKeys.Control) || overlays.Items.Count <= PluginSettings.MaxInputOverlays);
        Key(System.Windows.Input.Key.Delete);
        scene.Check("Delete removes one and selects nothing", overlays.Items.Count == count + 1 && overlays.Selected is null);
        Key(System.Windows.Input.Key.Z, ModifierKeys.Control);
        Key(System.Windows.Input.Key.Z, ModifierKeys.Control);
        Key(System.Windows.Input.Key.Z, ModifierKeys.Control);
        scene.Check("undoing three times is back to two", overlays.Items.Count == count);
        Key(System.Windows.Input.Key.Y, ModifierKeys.Control);
        scene.Check("redo brings the copy back", overlays.Items.Count == count + 1);
        Key(System.Windows.Input.Key.Z, ModifierKeys.Control);

        var locked = overlays.Items[1];
        overlays.Selected = locked;
        Key(System.Windows.Input.Key.L, ModifierKeys.Control);
        var before = locked.Settings;
        Key(System.Windows.Input.Key.Right);
        Key(System.Windows.Input.Key.Add);
        view.Press(Middle(locked));
        view.Drag(new Point(40, 40));
        view.Release();
        Key(System.Windows.Input.Key.Delete);
        scene.Check("a locked overlay doesn't move, resize or go away", overlays.Items.Contains(locked) && locked.Settings == before);
        overlays.Selected = locked;
        await scene.SnapAsync("20c-Overlays-locked").ConfigureAwait(true);
        Key(System.Windows.Input.Key.L, ModifierKeys.Control);
        overlays.DeselectCommand.Execute(null);
        await scene.SnapAsync("20d-Overlays-nothing-selected").ConfigureAwait(true);

        while (overlays.Items.Count > 0)
            overlays.RemoveCommand.Execute(overlays.Items[0]);
        await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(true);
    }

    private static async Task LeaveWithChangesAsync(SceneContext scene)
    {
        var answer = LeaveChoice.Stay;
        var asked = new List<string>();
        var previous = UnsavedChanges.AnswerForChecks;
        UnsavedChanges.AnswerForChecks = text =>
        {
            asked.Add(text);
            return answer;
        };
        async Task GoAsync(Page page)
        {
            scene.ViewModel.CurrentPage = page;
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        }
        try
        {
            var settings = scene.ViewModel.Settings;
            await GoAsync(Page.Settings).ConfigureAwait(true);
            await GoAsync(Page.Home).ConfigureAwait(true);
            scene.Check("leaving Settings without edits doesn't ask", asked.Count == 0 && scene.ViewModel.CurrentPage == Page.Home);

            await GoAsync(Page.Settings).ConfigureAwait(true);
            var seconds = settings.ClipSeconds;
            settings.ClipSeconds = 45;
            await GoAsync(Page.Home).ConfigureAwait(true);
            scene.Check("Keep editing stays with the edit", asked.Count == 1 && scene.ViewModel.CurrentPage == Page.Settings && settings.ClipSeconds == 45);
            answer = LeaveChoice.Discard;
            await GoAsync(Page.Home).ConfigureAwait(true);
            scene.Check("Discard leaves without saving", scene.ViewModel.CurrentPage == Page.Home && scene.Services.GlobalSettings.Replay.ClipSeconds == seconds);
            await GoAsync(Page.Settings).ConfigureAwait(true);
            scene.Check("and the edit is gone", settings.ClipSeconds == seconds);
            settings.ClipSeconds = 45;
            answer = LeaveChoice.Save;
            await GoAsync(Page.Home).ConfigureAwait(true);
            scene.Check("Save saves and leaves", scene.ViewModel.CurrentPage == Page.Home && scene.Services.GlobalSettings.Replay.ClipSeconds == 45);

            var profiles = scene.ViewModel.Profiles;
            await GoAsync(Page.Profiles).ConfigureAwait(true);
            await profiles.NewProfileCommand.ExecuteAsync(null).ConfigureAwait(true);
            profiles.Name = "Blank";
            await profiles.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
            await profiles.NewProfileCommand.ExecuteAsync(null).ConfigureAwait(true);
            profiles.Name = "Edited";
            asked.Clear();
            answer = LeaveChoice.Stay;
            profiles.SetUpInputOverlaysCommand.Execute(null);
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            scene.Check("Set up on Preview asks first", asked.Count == 1 && scene.ViewModel.CurrentPage == Page.Profiles);
            profiles.Selected = profiles.Profiles.First(p => p.Profile.Name == "Blank");
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            scene.Check("picking another profile asks, and Keep editing keeps the form", asked.Count == 2 && profiles.Name == "Edited" && profiles.Selected?.Profile.Name != "Blank");
            scene.Report.Add("       says: " + string.Join(" | ", asked));
            profiles.OverlayChoice = ProfileOverlays.None;
            await scene.SnapAsync("21a-Profiles-unsaved").ConfigureAwait(true);
        var place = profiles.Rows.First(r => r.Label == "Overlay position");
        place.Selected = place.Options.First(o => o.Label == "Custom");
        place.SpotAcross = 40;
        place.SpotDown = 75;
        scene.Check("a profile can put the overlay on a spot of its own", place.IsCustomSpot && place.Value == "custom:0.4,0.75"
            && profiles.HasUnsavedChanges);
        await Task.Delay(300).ConfigureAwait(true);
        var overlayWindow = System.Windows.Application.Current.Windows.OfType<OverlayWindow>().FirstOrDefault();
        var area = System.Windows.SystemParameters.WorkArea;
        var spot = overlayWindow is null ? (0.0, 0.0)
            : Core.Settings.OverlayLayout.Place(area.Left, area.Top, area.Width, area.Height, overlayWindow.ActualWidth, overlayWindow.ActualHeight, (0.4, 0.75));
        scene.Check("the real overlay moves with Across and Down, before Save", overlayWindow is not null
            && Math.Abs(overlayWindow.Left - spot.Item1) < 2 && Math.Abs(overlayWindow.Top - spot.Item2) < 2);
        ScrollIntoView(scene.Window, "Overlay text color");
        await scene.SnapAsync("21e-Profiles-overlay-rows").ConfigureAwait(true);
            if (FindChildren<System.Windows.Controls.TextBlock>(scene.Window).FirstOrDefault(t => t.Text == "Plugins" && FindAncestor<ProfilesView>(t) is not null) is { } title)
                title.BringIntoView(new Rect(0, 0, 10, 300));
            await scene.SnapAsync("21b-Profiles-no-overlays").ConfigureAwait(true);
            answer = LeaveChoice.Save;
            profiles.SetUpInputOverlaysCommand.Execute(null);
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
            var overlays = scene.ViewModel.Preview.Overlays;
            scene.Check("Save goes on to Preview with that profile and None", scene.ViewModel.CurrentPage == Page.Preview && overlays.Target?.Label == "Edited" && overlays.Mode == ProfileOverlays.None);
            await scene.SnapAsync("21c-Preview-no-overlays").ConfigureAwait(true);

            var dialog = Dialogs.NewSaveDialog(asked[0]);
            dialog.Owner = scene.Window;
            dialog.Show();
            await SnapAsync(dialog, scene.Directory, "21d-Save-pop-up").ConfigureAwait(true);
            dialog.Close();
        }
        finally
        {
            UnsavedChanges.AnswerForChecks = previous;
        }
    }

    /// <summary>The help center: start, search, a topic, a link into Settings, and F1.</summary>
    private static async Task UseHelpAsync(SceneContext scene)
    {
        var guide = scene.ViewModel.Guide;
        T Shown<T>() where T : DependencyObject => FindChild<T>(scene.Window)!;
        scene.ViewModel.CurrentPage = Page.Clips;
        scene.ViewModel.HelpCommand.Execute(null);
        await scene.SnapAsync("40a-Help-library").ConfigureAwait(true);
        scene.Check("F1 on the Library opens its topic", scene.ViewModel.CurrentPage == Page.Guide && guide.Topic?.Title == "Library");
        scene.ViewModel.HelpCommand.Execute(null);
        await scene.SnapAsync("40b-Help-start").ConfigureAwait(true);
        scene.Check("F1 again goes to the start", guide.IsStart);
        guide.Search = "overlay lock";
        await scene.SnapAsync("40c-Help-search").ConfigureAwait(true);
        scene.Check("search finds the section", guide.Hits.Any(h => h.Section.Title == "Locking overlays"));
        guide.OpenCommand.Execute("locking-overlays");
        await Task.Delay(500).ConfigureAwait(true);
        await scene.SnapAsync("40d-Help-section").ConfigureAwait(true);
        scene.Check("the topic has the keyboard", Keyboard.FocusedElement is DependencyObject focused && ReferenceEquals(focused, Shown<GuideView>().Reader));
        guide.BackCommand.Execute(null);
        scene.Check("back goes to the results", guide.IsSearching);
        guide.Search = "";
        foreach (var id in new[] { "shortcuts", "something-isn-t-working", "editor", "themes-and-layout", "transcription-optional" })
        {
            guide.OpenCommand.Execute(id);
            scene.Check($"{id} opens", guide.Topic?.Id == id);
            await Task.Delay(300).ConfigureAwait(true);
            await scene.SnapAsync("41-Help-" + id).ConfigureAwait(true);
        }
        guide.Follow("Settings/Storage");
        await Task.Delay(1500).ConfigureAwait(true);
        await scene.SnapAsync("42-Help-to-settings").ConfigureAwait(true);
        scene.Check("a link opens Settings at the section", scene.ViewModel.CurrentPage == Page.Settings && Shown<SettingsView>().Scroller.VerticalOffset > 500);
    }

    /// <summary>Three pages in every theme, the rest of the app in the light one, then the theme editor.</summary>
    private static async Task EveryThemeAsync(SceneContext scene)
    {
        var appearance = scene.ViewModel.Settings.Appearance;
        async Task UseAsync(string id)
        {
            appearance.PickCommand.Execute(appearance.Groups.SelectMany(g => g.Cards).First(c => c.Theme.Id == id));
            await Task.Delay(300).ConfigureAwait(true);
        }
        async Task QuickSnapAsync(string name)
        {
            await Task.Delay(700).ConfigureAwait(true);
            Save(scene.Window, Path.Combine(scene.Directory, name + ".png"));
        }
        SettingsView Page1() => FindChild<SettingsView>(scene.Window)!;
        void ShowThemes() => FindChild<AppearanceView>(scene.Window)!.BringIntoView(new Rect(0, 0, 10, 600));

        scene.ViewModel.CurrentPage = Page.Settings;
        await Task.Delay(1500).ConfigureAwait(true);
        ShowThemes();
        await Task.Delay(500).ConfigureAwait(true);
        var offset = Page1().Scroller.VerticalOffset;
        await UseAsync("light").ConfigureAwait(true);
        await Task.Delay(700).ConfigureAwait(true);
        scene.Check($"Settings keeps its place ({offset:0} and {Page1().Scroller.VerticalOffset:0})", offset > 100 && Math.Abs(offset - Page1().Scroller.VerticalOffset) < 2);
        scene.Check("the picked theme has the keyboard", Keyboard.FocusedElement is FrameworkElement { DataContext: ThemeCard { IsCurrent: true } });
        scene.Check("saved", scene.Services.GlobalSettings.Appearance.ThemeId == "light");

        foreach (var theme in Core.Appearance.Themes.All)
        {
            await UseAsync(theme.Id).ConfigureAwait(true);
            scene.ViewModel.CurrentPage = Page.Home;
            await QuickSnapAsync($"30-{theme.Id}-home").ConfigureAwait(true);
            scene.ViewModel.CurrentPage = Page.Clips;
            scene.ViewModel.Library.Selected = scene.ViewModel.Library.Items.FirstOrDefault();
            await QuickSnapAsync($"30-{theme.Id}-library").ConfigureAwait(true);
            scene.ViewModel.CurrentPage = Page.Settings;
            await QuickSnapAsync($"30-{theme.Id}-settings").ConfigureAwait(true);
        }

        await UseAsync("light").ConfigureAwait(true);
        var editor = scene.ViewModel.Editor;
        editor.LoadClips(scene.ViewModel.Library.Items.Where(i => i.IsVideo && !i.IsMissing).Take(3).Select(i => i.Record).ToList());
        foreach (var page in new[] { Page.Preview, Page.Sessions, Page.Editor, Page.Markup, Page.Profiles, Page.Diagnostics, Page.Setup, Page.Guide, Page.Credits })
        {
            scene.ViewModel.CurrentPage = page;
            await scene.SnapAsync($"31-light-{page}").ConfigureAwait(true);
        }
        editor.CloseProjectCommand.Execute(null);

        await UseAsync("cyberpunk").ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Settings;
        await Task.Delay(1000).ConfigureAwait(true);
        appearance.NewThemeCommand.Execute(null);
        await Task.Delay(500).ConfigureAwait(true);
        appearance.Parts[0].Hex = "#2a1a3d";
        appearance.Parts[1].Hue = 320;
        appearance.Parts[2].Hex = "#222";
        appearance.Parts[3].Hex = "#12";
        scene.Check("sliders write the hex code", appearance.Parts[1].Hex != "#FCEE0A");
        scene.Check("a half-typed code can't be saved", !await appearance.SaveChangesAsync().ConfigureAwait(true) && appearance.Problem.Length > 0);
        await scene.SnapAsync("32a-Theme-editor-problem").ConfigureAwait(true);
        appearance.Parts[3].Hex = "#7CFF6B";
        appearance.Name = "Grape soda";
        await scene.SnapAsync("32b-Theme-editor").ConfigureAwait(true);
        appearance.SaveThemeCommand.Execute(null);
        scene.Check("saved and in use", scene.Services.GlobalSettings.Appearance is { Current.Name: "Grape soda", CustomThemes.Count: 1 });
        await Task.Delay(500).ConfigureAwait(true);
        ShowThemes();
        await scene.SnapAsync("32c-Theme-own").ConfigureAwait(true);

        scene.ViewModel.Settings.SimpleLayout = true;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await scene.SnapAsync("32d-Simple-layout").ConfigureAwait(true);
        scene.ViewModel.Settings.SimpleLayout = false;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        scene.Check("the theme is back after the simple layout", Themes.Palette.Color("Background") != Themes.Palette.DefaultColor("Background"));
        await UseAsync(Core.Appearance.Theme.DarkId).ConfigureAwait(true);
    }

    /// <summary>The seeded clips were found by a scan, so cleanup may only have them once the user says so.</summary>
    private static async Task AllowCleanupAsync(SceneContext scene)
    {
        var library = scene.ViewModel.Library;
        scene.ViewModel.CurrentPage = Page.Clips;
        await library.RefreshAsync().ConfigureAwait(true);
        // The page may not be built yet when the list has loaded.
        await SceneContext.UntilAsync(() => FindChild<LibraryView>(scene.Window) is not null).ConfigureAwait(true);
        var list = FindChild<LibraryView>(scene.Window)!.Items;
        list.SelectedItem = library.Items.First(i => i.IsVideo);
        var id = library.Selected!.Id;
        scene.Check("a found clip is left alone at first", library.Selected is { CanReleaseToCleanup: true, IsReleasedToCleanup: false });
        FindChildren<System.Windows.Controls.CheckBox>(scene.Window).First(c => (string?)c.Content == "Let automatic cleanup remove this").BringIntoView();
        await scene.SnapAsync("23a-Library-left-alone").ConfigureAwait(true);

        library.ToggleCleanupCommand.Execute(null);
        await SceneContext.UntilAsync(() => library.Selected?.IsReleasedToCleanup == true).ConfigureAwait(true);
        scene.Check("allowing it is saved", scene.Services.Clips.Get(id)?.Origin == Core.Library.ClipOrigin.Released);
        await scene.SnapAsync("23b-Library-cleanup-allowed").ConfigureAwait(true);

        var menu = (System.Windows.Controls.ContextMenu)FindChild<LibraryView>(scene.Window)!.Resources["ItemMenu"];
        menu.PlacementTarget = FindChildren<System.Windows.Controls.Border>(list).First(b => b.ContextMenu == menu);
        menu.IsOpen = true;
        await Task.Delay(500).ConfigureAwait(true);
        var entry = menu.Items.OfType<System.Windows.Controls.MenuItem>().First(m => (string?)m.Header == "Let cleanup remove this");
        scene.Check("the menu shows it ticked", entry is { IsVisible: true, IsChecked: true });
        menu.IsOpen = false;
    }

    /// <summary>
    /// A session's summary line with clips saved while it recorded and its bookmarks, a clip played from it, the
    /// one-click highlight reel, and the Settings option that moves old clips instead of deleting them.
    /// </summary>
    private static async Task SessionSummaryAsync(SceneContext scene)
    {
        var services = scene.Services;
        var clips = services.Clips.All().Where(r => r.Kind == Core.Library.ClipKind.Clip && File.Exists(r.FilePath)).OrderBy(r => r.CreatedUtc).ToList();
        var source = clips.First(c => c.DurationSeconds >= 8);
        var folder = Path.Combine(services.LibraryRoot, "Sessions", "Snapshot Game");
        Directory.CreateDirectory(folder);
        var recording = Path.Combine(folder, "summary" + Path.GetExtension(source.FilePath));
        File.Copy(source.FilePath, recording, overwrite: true);
        // Started a little before the first seeded clip was saved, so the seeded clips land on the line.
        var started = clips[0].CreatedUtc.AddSeconds(-clips[0].DurationSeconds - 60);
        var ended = started.AddMinutes(20);
        services.Sessions.Start(new Core.Library.SessionRecord("snap-summary", recording, "Snapshot Game", started, ended, Core.Library.SessionStatus.Completed));
        services.Sessions.Finish("snap-summary", ended, Core.Library.SessionStatus.Completed);
        services.Sessions.AddBookmark(new Core.Library.BookmarkRecord("snap-s1", "snap-summary", 3, started.AddSeconds(3), "Clutch", ""));
        services.Sessions.AddBookmark(new Core.Library.BookmarkRecord("snap-s2", "snap-summary", 7, started.AddSeconds(7), "", ""));

        var sessions = scene.ViewModel.Sessions;
        scene.ViewModel.CurrentPage = Page.Sessions;
        sessions.Refresh();
        sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "snap-summary");
        await Task.Delay(500).ConfigureAwait(true);
        var onLine = sessions.Timeline.Count(e => e.Kind == Core.Library.TimelineKind.Clip);
        scene.Check($"clips saved while it recorded are on the line ({onLine})", onLine > 0);
        scene.Check("so are both bookmarks", sessions.Timeline.Count(e => e.Kind == Core.Library.TimelineKind.Bookmark) == 2);
        scene.Check($"the summary counts them: \"{sessions.TimelineSummary}\"", sessions.TimelineSummary.Contains("2 bookmarks") && sessions.TimelineSummary.Contains("clip"));
        var strip = FindChild<Views.SessionTimelineStrip>(scene.Window);
        scene.Check("the strip is drawn across the page", strip is { IsVisible: true, ActualWidth: > 300 });
        await scene.SnapAsync("03f-Sessions-timeline").ConfigureAwait(true);

        var clipEntry = sessions.Timeline.First(e => e.Kind == Core.Library.TimelineKind.Clip);
        sessions.OpenTimelineEntryCommand.Execute(clipEntry);
        scene.Check("clicking a saved clip plays it", sessions.PreviewPath is { } played && services.Clips.Get(clipEntry.Id)?.FilePath == played);

        await sessions.MakeReelCommand.ExecuteAsync(null).ConfigureAwait(true);
        var reel = services.Clips.All().FirstOrDefault(r => r.SessionId == "snap-summary" && r.FilePath.Contains("highlight reel"));
        scene.Check($"the reel is in the Library ({sessions.Message})", reel is not null && File.Exists(reel.FilePath) && sessions.Message.StartsWith("Highlight reel saved"));
        // Bookmarks at 3 s and 7 s overlap, so they play once: at most the recording's own length.
        scene.Check($"overlapping moments play once ({reel?.DurationSeconds:0.0} s)", reel is { DurationSeconds: > 1 } && reel.DurationSeconds <= source.DurationSeconds + 0.5);
        scene.Check("the reel isn't listed as saved during the session", sessions.Timeline.All(e => e.Id != reel?.Id));
        await scene.SnapAsync("03g-Sessions-reel").ConfigureAwait(true);

        // Settings: with a folder for old clips, cleanup's words say move.
        scene.ViewModel.CurrentPage = Page.Settings;
        var settings = scene.ViewModel.Settings;
        await Task.Delay(500).ConfigureAwait(true);
        foreach (var expander in FindChildren<System.Windows.Controls.Expander>(scene.Window))
            expander.IsExpanded = true;
        settings.ArchiveRoot = @"E:\Old clips";
        await Task.Delay(300).ConfigureAwait(true);
        ScrollIntoView(scene.Window, "Move old clips to (for example a second drive)");
        await scene.SnapAsync("41m-Settings-move-old-clips").ConfigureAwait(true);
        scene.Check("cleanup offers to move, not delete", settings.AutoCleanupLabel.Contains("move old clips") && settings.RetentionLabel.StartsWith("Move"));
        settings.ClearArchiveCommand.Execute(null);
        scene.Check("clearing it goes back to deleting", settings.AutoCleanupLabel.Contains("delete old clips"));
        settings.RevertCommand.Execute(null);
    }

    /// <summary>Quick Trim in the Library: a range set from the player, saved as a lossless copy next to the original.</summary>
    private static async Task QuickTrimAsync(SceneContext scene)
    {
        var library = scene.ViewModel.Library;
        scene.ViewModel.CurrentPage = Page.Clips;
        await library.RefreshAsync().ConfigureAwait(true);
        await SceneContext.UntilAsync(() => FindChild<LibraryView>(scene.Window) is not null).ConfigureAwait(true);
        var list = FindChild<LibraryView>(scene.Window)!.Items;
        list.SelectedItem = library.Items.First(i => i.IsVideo && !i.IsMissing && i.Record.DurationSeconds >= 8);
        await Task.Delay(500).ConfigureAwait(true);
        var original = library.Selected!.Record;

        library.StartTrimCommand.Execute(null);
        scene.Check("a fresh trim keeps it all, so there's nothing to save yet", library.IsTrimming && !library.CanSaveTrim);
        library.SetTrimStart(2);
        library.SetTrimEnd(1); // before the start: pushed to a second after it
        scene.Check("the end can't go before the start", Math.Abs(library.Trim.End - 3) < 0.01);
        library.SetTrimEnd(6);
        await scene.SnapAsync("17z-Library-quick-trim").ConfigureAwait(true);

        await library.SaveTrimCommand.ExecuteAsync(null).ConfigureAwait(true);
        await library.RefreshAsync().ConfigureAwait(true);
        var copy = library.Items.Select(i => i.Record).FirstOrDefault(r => r.ParentId == original.Id && r.FilePath.Contains(" trimmed"));
        scene.Check("the copy is in the Library next to the original", copy is not null && Path.GetDirectoryName(copy.FilePath) == Path.GetDirectoryName(original.FilePath));
        // The test clips have one keyframe at the start, so the lossless cut may begin there: 4 to 6 seconds.
        scene.Check($"the copy ends at End and is 4 to 6 seconds (it's {copy?.DurationSeconds:0.0})", copy is { DurationSeconds: >= 3.8 and <= 6.2 });
        scene.Check("the original is unchanged", File.Exists(original.FilePath) && new FileInfo(original.FilePath).Length == original.SizeBytes);
        scene.Check("the panel closes with a note", !library.IsTrimming && library.TrimMessage.StartsWith("Saved"));
    }

    /// <summary>A clip saved in the background refreshes the list. That mustn't disturb what's being typed next to it.</summary>
    private static async Task KeepTypingAsync(SceneContext scene)
    {
        var library = scene.ViewModel.Library;
        scene.ViewModel.CurrentPage = Page.Clips;
        await library.RefreshAsync().ConfigureAwait(true);
        await SceneContext.UntilAsync(() => FindChild<LibraryView>(scene.Window) is not null).ConfigureAwait(true);
        var list = FindChild<LibraryView>(scene.Window)!.Items;
        list.SelectedItem = library.Items.First(i => i.IsVideo);
        await Task.Delay(500).ConfigureAwait(true);
        var id = library.Selected!.Id;
        var box = FindChildren<System.Windows.Controls.TextBox>(scene.Window).First(b => b.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.ResolvedSourcePropertyName == nameof(library.EditNotes));
        box.Focus();
        box.Text = "half a sentence";
        box.CaretIndex = 4;
        var hadFocus = box.IsFocused;
        scene.Services.Library.SetMarks(id, new Core.Library.ClipMarks { Tags = ["from elsewhere"] });
        await library.RefreshAsync().ConfigureAwait(true);
        await Task.Delay(300).ConfigureAwait(true);
        scene.Check("the note being typed stays", library.EditNotes == "half a sentence" && box.Text == "half a sentence");
        scene.Check("so do the caret and the focus", box.CaretIndex == 4 && hadFocus && box.IsFocused);
        scene.Check("a field nobody touched shows the new value", library.EditTags == "from elsewhere");
        scene.Check("the same clip is still selected in the list", list.SelectedItem == library.Selected && library.Selected?.Id == id && library.MultiSelection.Count == 1);

        list.SelectedItem = library.Items.First(i => i.Id != id);
        scene.Check("another clip shows its own note", library.EditNotes == library.Selected!.Record.Notes);

        list.SelectedItems.Clear();
        foreach (var item in library.Items.Take(2).ToList())
            list.SelectedItems.Add(item);
        library.SharedTagsText = "half a ta";
        await library.RefreshAsync().ConfigureAwait(true);
        await Task.Delay(300).ConfigureAwait(true);
        scene.Check("tags being typed for several clips stay", library.SharedTagsText == "half a ta" && library.HasSeveral && list.SelectedItems.Count == 2);
        list.SelectedItems.Clear();
        scene.Check("deselecting everything empties the pane", library.Selected is null && library.MultiSelection.Count == 0);
    }

    /// <summary>The Preview page's profile picker while a game with a profile is opened and closed.</summary>
    /// <summary>Records two real sessions of the test picture, without sound, and bookmarks them from the Sessions page.</summary>
    private static async Task BookmarkSessionAsync(SceneContext scene)
    {
        var (services, sessions) = (scene.Services, scene.ViewModel.Sessions);
        var audio = services.GlobalSettings.Audio;
        await services.UpdateSettingsAsync(services.GlobalSettings with
        {
            Audio = audio with { Desktop = audio.Desktop with { Enabled = false }, Microphone = audio.Microphone with { Enabled = false } },
        }).ConfigureAwait(true);
        var actions = ((App)Application.Current).Actions!;
        scene.ViewModel.CurrentPage = Page.Sessions;

        async Task<SessionItem?> RecordAsync(int bookmarks)
        {
            await actions.StartRecordingAsync().ConfigureAwait(true);
            for (var i = 0; i < bookmarks; i++)
            {
                await Task.Delay(1500).ConfigureAwait(true);
                actions.AddBookmark();
            }
            await Task.Delay(1500).ConfigureAwait(true);
            return sessions.Sessions.FirstOrDefault(s => s.Session.Id == services.Recorder.SessionId);
        }

        var running = await RecordAsync(1).ConfigureAwait(true);
        scene.Check("the running session is listed with its bookmark: " + running?.Detail, running?.Detail == "Recording now · 1 bookmark");
        scene.Check("and the bookmark shows right away", running is not null && sessions.Selected == running && sessions.Bookmarks.Count == 1);
        await actions.StopRecordingAsync().ConfigureAwait(true);
        await Task.Delay(500).ConfigureAwait(true);
        var first = sessions.Selected!.Session.Id;

        running = await RecordAsync(3).ConfigureAwait(true);
        scene.Check("the next one leaves the selection alone while it runs", sessions.Selected?.Session.Id == first && running?.BookmarkCount == 3);
        var second = services.Recorder.SessionId;
        await actions.StopRecordingAsync().ConfigureAwait(true);
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check("it's picked when it ends: " + sessions.Selected?.Detail, sessions.Selected?.Session.Id == second && sessions.Bookmarks.Count == 3 && sessions.Selected!.Detail.EndsWith(" · 3 bookmarks", StringComparison.Ordinal));

        await sessions.WatchRecordingCommand.ExecuteAsync(null).ConfigureAwait(true);
        await Task.Delay(2000).ConfigureAwait(true);
        var player = FindChild<ClipPlayer>(scene.Window)!;
        player.Pause();
        var marks = player.MarkBar.Children.OfType<System.Windows.Controls.Button>().ToList();
        scene.Check("three marks above the time bar", marks.Count == 3 && player.MarkBar.IsVisible);
        marks[1].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(500).ConfigureAwait(true);
        var knob = FindChild<System.Windows.Controls.Primitives.Thumb>(player.Seek)!;
        double Middle(FrameworkElement e) => e.TranslatePoint(new Point(e.ActualWidth / 2, 0), player).X;
        scene.Check($"a click goes there: {player.Seek.Value:0.00} s, {Middle(knob) - Middle(marks[1]):0.0} px apart",
            Math.Abs(player.Seek.Value - sessions.Bookmarks[1].Bookmark.OffsetSeconds) < 0.2 && Math.Abs(Middle(knob) - Middle(marks[1])) < 3);
        await scene.SnapAsync("28a-Sessions-marks").ConfigureAwait(true);

        var watched = sessions.PreviewPath;
        services.NotifyLibraryChanged();
        await Task.Delay(300).ConfigureAwait(true);
        scene.Check("a refresh of the list doesn't stop the player", watched is not null && sessions.PreviewPath == watched && player.MarkBar.Children.Count == 3);
        await RecordAsync(1).ConfigureAwait(true);
        await actions.StopRecordingAsync().ConfigureAwait(true);
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check("a recording that ends doesn't take away what's being watched", sessions.Selected?.Session.Id == second && sessions.PreviewPath == watched && sessions.Sessions.Count >= 3);

        await sessions.PreviewCommand.ExecuteAsync(sessions.Bookmarks[0]).ConfigureAwait(true);
        await Task.Delay(1500).ConfigureAwait(true);
        scene.Check("the preview of one bookmark has no marks", sessions.PreviewPath != watched && !player.MarkBar.IsVisible);

        // Keeping a loud moment: shown like any other bookmark, and the player goes on with it.
        var moment = BookmarkItem.Suggest(sessions.Selected!.Session, new Core.Media.LoudMoment(0.5, 12, 1));
        sessions.Suggestions.Add(moment);
        sessions.PreviewBookmark = moment;
        sessions.KeepAsBookmarkCommand.Execute(moment);
        scene.Check("a kept loud moment is listed first and counted: " + sessions.Message, sessions.Bookmarks[0].Label == "Loud moment"
            && sessions.Selected!.BookmarkCount == 4 && sessions.Suggestions.Count == 0 && sessions.PreviewBookmark == sessions.Bookmarks[0] && sessions.HasPreview);
        sessions.StopPreview();
        await scene.SnapAsync("28b-Sessions-counts").ConfigureAwait(true);
    }

    /// <summary>Every state of the bar at the top and of Settings, Updates. Nothing here goes online.</summary>
    private static async Task OfferUpdatesAsync(SceneContext scene)
    {
        var updates = scene.Services.Updates;
        var view = scene.ViewModel.Settings.Updates;
        var next = new Version(9, 8, 7);
        async Task ShowCardAsync()
        {
            scene.ViewModel.CurrentPage = Page.Home;
            scene.ViewModel.Settings.OpenAt = "Updates";
            scene.ViewModel.CurrentPage = Page.Settings;
            await Task.Delay(500).ConfigureAwait(true);
        }

        scene.ViewModel.CurrentPage = Page.Home;
        scene.Check("no bar without an update", !view.ShowBanner && updates.Stage == UpdateStage.None);
        scene.Check("a build from the source code can't update itself", !updates.CanInstall && updates.IsDevelopmentBuild);
        await ShowCardAsync().ConfigureAwait(true);
        await scene.SnapAsync("40a-Updates-none").ConfigureAwait(true);

        foreach (var (name, stage, progress, problem) in new[]
        {
            ("available", UpdateStage.Available, 0.0, ""),
            ("downloading", UpdateStage.Downloading, 0.43, ""),
            ("ready", UpdateStage.Ready, 1, ""),
            ("restart", UpdateStage.RestartOnly, 1, ""),
            ("problem", UpdateStage.Failed, 0, "The download was damaged, so it was deleted. Try again, or get it from the download page."),
            ("failed", UpdateStage.Failed, 0, ""),
        })
        {
            updates.Pretend(stage, next, progress, problem);
            scene.Check($"the bar shows ({name}): {view.Text}", view.ShowBanner);
            await ShowCardAsync().ConfigureAwait(true);
            await scene.SnapAsync($"40b-Updates-{name}").ConfigureAwait(true);
        }

        updates.Pretend(UpdateStage.Available, next);
        view.OpenNotesCommand.Execute(null);
        var releases = scene.ViewModel.Changelog.Releases;
        scene.Check("What's new opens the page, with the update on top", scene.ViewModel.CurrentPage == Page.Changelog && releases[0] is { IsNewer: true, Release.VersionText: "9.8.7" });
        scene.Check("and the older versions below, each once", releases.Count > 1 && releases.Skip(1).All(r => !r.IsNewer || r.Release.Version < next) && releases.DistinctBy(r => r.Release.Version).Count() == releases.Count);
        await Task.Delay(500).ConfigureAwait(true);
        await scene.SnapAsync("41a-Changelog").ConfigureAwait(true);

        // The longest text and the most buttons in the smallest window.
        var (width, height) = (scene.Window.Width, scene.Window.Height);
        (scene.Window.Width, scene.Window.Height) = (scene.Window.MinWidth, scene.Window.MinHeight);
        updates.Pretend(UpdateStage.Failed, next, 0, "The download was damaged, so it was deleted. Try again, or get it from the download page.");
        scene.ViewModel.CurrentPage = Page.Clips;
        await scene.SnapAsync("40c-Updates-small-problem").ConfigureAwait(true);
        updates.Pretend(UpdateStage.Available, next);
        await scene.SnapAsync("40d-Updates-small").ConfigureAwait(true);
        await ShowCardAsync().ConfigureAwait(true);
        await scene.SnapAsync("40d-Updates-small-settings").ConfigureAwait(true);
        updates.Pretend(UpdateStage.None, next);
        scene.ViewModel.CurrentPage = Page.Changelog;
        await Task.Delay(500).ConfigureAwait(true);
        await scene.SnapAsync("41b-Changelog-small").ConfigureAwait(true);
        updates.Pretend(UpdateStage.Available, next);
        (scene.Window.Width, scene.Window.Height) = (width, height);

        scene.ViewModel.CurrentPage = Page.Editor;
        await scene.SnapAsync("40e-Updates-editor").ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Setup;
        await scene.SnapAsync("40f-Updates-setup").ConfigureAwait(true);
        view.Checks = false;
        scene.Check("the check box in setup turns checks off, and is saved", view.Mode == UpdateMode.Off && scene.Services.GlobalSettings.Updates.Mode == UpdateMode.Off);
        view.Checks = true;
        scene.ViewModel.CurrentPage = Page.Home;

        view.CloseBannerCommand.Execute(null);
        scene.Check("closing hides it", !view.ShowBanner);
        updates.Pretend(UpdateStage.Available, new Version(9, 9, 0));
        scene.Check("a newer version brings it back", view.ShowBanner);
        view.SilenceCommand.Execute(null);
        updates.Pretend(UpdateStage.Available, new Version(9, 9, 1));
        scene.Check("Don't show again is for good, and saved", !view.ShowBanner && !scene.Services.GlobalSettings.Updates.ShowBanner);
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        scene.Check("Save settings keeps that choice", !scene.Services.GlobalSettings.Updates.ShowBanner);
        view.ShowsBanner = true;
        scene.Check("and it can be undone", view.ShowBanner);

        var appearance = scene.ViewModel.Settings.Appearance;
        appearance.PickCommand.Execute(appearance.Groups.SelectMany(g => g.Cards).First(c => c.Theme.Id == "light"));
        await ShowCardAsync().ConfigureAwait(true);
        await scene.SnapAsync("40g-Updates-light").ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Changelog;
        await Task.Delay(500).ConfigureAwait(true);
        await scene.SnapAsync("41c-Changelog-light").ConfigureAwait(true);
        appearance.PickCommand.Execute(appearance.Groups.SelectMany(g => g.Cards).First(c => c.Theme.Id == Core.Appearance.Theme.DarkId));
        scene.ViewModel.Settings.SimpleLayout = true;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await ShowCardAsync().ConfigureAwait(true);
        await scene.SnapAsync("40h-Updates-simple").ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Changelog;
        await Task.Delay(500).ConfigureAwait(true);
        await scene.SnapAsync("41d-Changelog-simple").ConfigureAwait(true);
        scene.ViewModel.Settings.SimpleLayout = false;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        updates.Pretend(UpdateStage.None, next);
    }

    // The capture warning on Home, and the sampler behind the first-time check, on pictures made here.
    private static async Task WarnAboutCaptureAsync(SceneContext scene)
    {
        scene.ViewModel.CurrentPage = Page.Home;
        scene.ViewModel.Home.CaptureWarning = "Clips of Valorant would be black. Game capture can't see it, often because of its anti-cheat.";
        await scene.SnapAsync("25a-Home-capture-warning").ConfigureAwait(true);
        scene.ViewModel.Home.CaptureWarning = "";

        byte[] Sampled(System.Windows.Media.Color color)
        {
            var path = Path.Combine(Path.GetTempPath(), $"clipforge-sample-{Guid.NewGuid():N}.png");
            var pixel = unchecked((int)(0xFF000000u | (uint)(color.R << 16 | color.G << 8 | color.B)));
            var picture = System.Windows.Media.Imaging.BitmapSource.Create(1920, 1080, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null,
                Enumerable.Repeat(pixel, 1920 * 1080).ToArray(), 1920 * 4);
            using (var stream = File.Create(path))
            {
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));
                encoder.Save(stream);
            }
            var luma = CaptureWatcher.Sample(path);
            File.Delete(path);
            return luma;
        }
        var black = Sampled(System.Windows.Media.Colors.Black);
        var gray = Sampled(System.Windows.Media.Colors.Gray);
        scene.Check("a picture is sampled to 64 by 36", black.Length == Core.Capture.CaptureCheck.SampleWidth * Core.Capture.CaptureCheck.SampleHeight);
        scene.Check("a black picture counts as black, a gray one doesn't", Core.Capture.CaptureCheck.IsBlack(black) && !Core.Capture.CaptureCheck.IsBlack(gray));
    }

    private static async Task ShowCreditsAsync(SceneContext scene)
    {
        scene.ViewModel.CurrentPage = Page.Credits;
        await Task.Delay(500).ConfigureAwait(true);
        var view = FindChild<CreditsView>(scene.Window)!;
        var links = FindChildren<System.Windows.Controls.Button>(view).Where(b => b.IsVisible && b.CommandParameter is string).Select(b => (string)b.CommandParameter).ToList();
        scene.Check($"{links.Count} links, all secure addresses", links.Count > 10 && links.All(l => Uri.TryCreate(l, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps));
        scene.Check("the app has an icon", System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) is { Width: 32 });
        await scene.SnapAsync("29a-Credits").ConfigureAwait(true);
        FindChild<System.Windows.Controls.ScrollViewer>(view)!.ScrollToEnd();
        await scene.SnapAsync("29b-Credits-end").ConfigureAwait(true);
        var (width, height) = (scene.Window.Width, scene.Window.Height);
        (scene.Window.Width, scene.Window.Height) = (scene.Window.MinWidth, scene.Window.MinHeight);
        FindChild<System.Windows.Controls.ScrollViewer>(view)!.ScrollToTop();
        await Task.Delay(300).ConfigureAwait(true);
        await scene.SnapAsync("29c-Credits-small").ConfigureAwait(true);
        (scene.Window.Width, scene.Window.Height) = (width, height);

        scene.ViewModel.Settings.SimpleLayout = true;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await scene.SnapAsync("29d-Credits-simple").ConfigureAwait(true);
        scene.ViewModel.Settings.SimpleLayout = false;
        await scene.ViewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
    }

    private static async Task FollowProfileAsync(SceneContext scene)
    {
        var (services, overlays) = (scene.Services, scene.ViewModel.Preview.Overlays);
        var plain = GameProfile.Create("Plain game", ["plain.exe"]);
        var other = GameProfile.Create("Other game", ["other.exe"]);
        // These games aren't running, so automatic switching would go back to the defaults in the middle of this.
        await services.UpdateSettingsAsync(services.GlobalSettings with { General = services.GlobalSettings.General with { ProfileChoice = GeneralSettings.NoProfile } }).ConfigureAwait(true);
        await services.SaveProfileAsync(plain).ConfigureAwait(true);
        await services.SaveProfileAsync(other).ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Preview;
        scene.ViewModel.Preview.ShowPlugins = true;
        overlays.ShowInUse();
        await Task.Delay(500).ConfigureAwait(true);
        async Task PlayAsync(GameProfile? profile)
        {
            await services.ActivateProfileAsync(profile, profile?.Executables[0] ?? "").ConfigureAwait(true);
            await Task.Delay(300).ConfigureAwait(true);
        }
        bool Shows(string id) => overlays.Target?.Value == id;

        scene.Check("starts on the default settings", Shows(""));
        await PlayAsync(plain).ConfigureAwait(true);
        scene.Check("opening the game picks its profile", Shows(plain.Id));
        await scene.SnapAsync("27a-Preview-game-opened").ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Home;
        scene.ViewModel.CurrentPage = Page.Preview;
        scene.Check("it's still picked after leaving the page", Shows(plain.Id));
        await PlayAsync(null).ConfigureAwait(true);
        scene.Check("closing it goes back to the defaults", Shows(""));
        await scene.SnapAsync("27b-Preview-game-closed").ConfigureAwait(true);

        overlays.Edit(other.Id);
        await PlayAsync(plain).ConfigureAwait(true);
        scene.Check("a profile picked by hand stays", Shows(other.Id));
        await PlayAsync(null).ConfigureAwait(true);

        overlays.ShowInUse();
        overlays.StartAddingCommand.Execute(null);
        await PlayAsync(plain).ConfigureAwait(true);
        scene.Check("it waits while a preset is being picked", Shows("") && overlays.IsPicking);
        overlays.CancelPickingCommand.Execute(null);
        scene.Check("and follows after that", Shows(plain.Id));
        await PlayAsync(null).ConfigureAwait(true);
        await services.UpdateSettingsAsync(services.GlobalSettings with { General = services.GlobalSettings.General with { ProfileChoice = GeneralSettings.AutomaticProfile } }).ConfigureAwait(true);
    }

    private static async Task TagSeveralAsync(SceneContext scene)
    {
        var library = scene.ViewModel.Library;
        scene.ViewModel.CurrentPage = Page.Clips;
        await library.RefreshAsync().ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        var list = FindChild<LibraryView>(scene.Window)!.Items;
        var ids = library.Items.Where(i => i.IsVideo).Take(3).Select(i => i.Id).ToList();
        IReadOnlyList<string> TagsOf(string id) => scene.Services.Clips.All().First(c => c.Id == id).Tags;
        scene.Services.Clips.ChangeTags(ids, ["ranked"], []);
        scene.Services.Clips.ChangeTags([ids[0]], ["funny"], []);
        await library.RefreshAsync().ConfigureAwait(true);
        list.SelectedItems.Clear();
        foreach (var item in library.Items.Where(i => ids.Contains(i.Id)).ToList())
            list.SelectedItems.Add(item);
        scene.Check("the panel edits three together", library.HasSeveral && library.SharedTagsText == "ranked" && library.OtherTagsText.Contains("funny", StringComparison.Ordinal));
        await scene.SnapAsync("22a-Library-several").ConfigureAwait(true);
        library.SharedTagsText = "clutch, with friends";
        await library.SaveSharedTagsCommand.ExecuteAsync(null).ConfigureAwait(true);
        scene.Check("tags added to all, the removed one gone, the odd one kept",
            ids.All(id => TagsOf(id).Contains("clutch") && TagsOf(id).Contains("with friends") && !TagsOf(id).Contains("ranked")) && TagsOf(ids[0]).Contains("funny"));
        scene.Check("still three selected after saving", list.SelectedItems.Count == 3 && library.HasSeveral);
        await scene.SnapAsync("22b-Library-several-saved").ConfigureAwait(true);

        var menu = (System.Windows.Controls.ContextMenu)FindChild<LibraryView>(scene.Window)!.Resources["ItemMenu"];
        menu.PlacementTarget = FindChildren<System.Windows.Controls.Border>(list).First(b => b.ContextMenu == menu);
        menu.IsOpen = true;
        await Task.Delay(500).ConfigureAwait(true);
        var copies = menu.Items.OfType<System.Windows.Controls.MenuItem>().First(m => (string?)m.Header == "Make a smaller copy");
        copies.IsSubmenuOpen = true;
        await Task.Delay(500).ConfigureAwait(true);
        scene.Report.Add($"       sizes: {string.Join(", ", copies.Items.Cast<SizeChoice>().Select(c => c.Megabytes?.ToString() ?? "typed"))}; enabled {copies.IsEnabled}; shown as: {string.Join(", ", copies.Items.Cast<object>().Select(i => copies.ItemContainerGenerator.ContainerFromItem(i) is System.Windows.Controls.MenuItem m ? FindChildren<System.Windows.Controls.TextBlock>(m).FirstOrDefault(t => t.Text.Length > 1)?.Text : "?"))}");
        menu.IsOpen = false;
        list.SelectedItems.Clear();

        // "Other size…": the number box, and what a wrong answer says. Shown, pictured, then cancelled.
        var dialog = new AppDialog("Make a smaller copy", "The most it may be, in MB. Discord's free limit is 10 MB.", "Make the copy", "Cancel", false);
        dialog.AskForInput("8", "Size in MB", input => int.TryParse(input, out var mb) && mb is >= 1 and <= 4000 ? null : "Type a whole number from 1 to 4000.");
        dialog.Owner = scene.Window;
        dialog.Show();
        dialog.InputBox.Text = "lots";
        dialog.ConfirmButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        scene.Check("a size that isn't a number keeps the dialog open", dialog.IsVisible);
        await SnapAsync(dialog, scene.Directory, "17y-Copy-size-dialog").ConfigureAwait(true);
        dialog.Close();
    }
}
