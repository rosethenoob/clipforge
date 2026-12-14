using System.Linq;
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipForge.App.ViewModels;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;

namespace ClipForge.App.Services;

/// <summary>
/// Test hook: <c>ClipForge.exe --ui-snapshots &lt;dir&gt;</c> renders every page
/// to PNG and then quits. Used by <c>scripts\ui-snapshots.ps1</c> to review
/// layout and copy.
/// </summary>
/// <remarks>
/// The window renders itself with RenderTargetBitmap. Desktop screen grabs
/// aren't used because they're unreliable here: a window on another virtual
/// desktop, or one covered by a game, captures as blank or as the wrong
/// pixels. RenderTargetBitmap draws the WPF visual tree directly, so the
/// image is exactly what the window would show, minus the native title bar.
/// </remarks>
internal static partial class UiSnapshots
{
    /// <summary>Time for async page content (thumbnails, DB queries, engine option lists) to arrive.</summary>
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(2);

    private static class NativeMethods
    {
        /// <summary>With no device handle, sets the volume of this program in the Windows volume mixer.</summary>
        [System.Runtime.InteropServices.DllImport("winmm.dll", ExactSpelling = true)]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern uint waveOutSetVolume(IntPtr device, uint volume);
    }

    public static string? ParseDirectory(string[] args)
    {
        var index = Array.IndexOf(args, "--ui-snapshots");
        return index >= 0 && index + 1 < args.Length ? Path.GetFullPath(args[index + 1]) : null;
    }

    public static async Task CaptureAsync(Window window, MainViewModel viewModel, string directory)
    {
        Directory.CreateDirectory(directory);
        // Scenes play clips while someone may be using the PC. Windows remembers this volume per program file, which is
        // safe here: an installed app doesn't contain this code, so it can't come back muted.
        _ = NativeMethods.waveOutSetVolume(IntPtr.Zero, 0);
        UnsavedChanges.AnswerForChecks = _ => LeaveChoice.Discard; // nobody is there to press a button
        if (Environment.GetEnvironmentVariable("CLIPFORGE_SNAPSHOT_ONLY") is { Length: > 0 } only)
        {
            await SnapScenesAsync(window, viewModel, directory, only.Split(',')).ConfigureAwait(true);
            return;
        }
        foreach (var page in Enum.GetValues<Page>())
        {
            viewModel.CurrentPage = page;
            await SnapAsync(window, directory, $"{(int)page:D2}-{page}").ConfigureAwait(true);
        }

        try
        {
            await CheckLivePreviewAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "preview-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        try
        {
            await SnapAnnotationAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "annotate-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        try
        {
            await SnapLargeLibraryAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "library-scale-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        try
        {
            await SnapSessionsAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "sessions-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        try
        {
            await SnapTranscriptionAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "transcription-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        // Setup wizard: every step, then a real 5-second test capture (throwaway data folder).
        var setup = viewModel.Setup;
        viewModel.CurrentPage = Page.Setup;
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        setup.StartCommand.Execute(null);
        foreach (var name in new[] { "08a-Setup-capture", "08b-Setup-quality", "08c-Setup-audio", "08d-Setup-shortcut" })
        {
            await SnapAsync(window, directory, name).ConfigureAwait(true);
            setup.NextCommand.Execute(null);
        }
        await SnapAsync(window, directory, "08e-Setup-test").ConfigureAwait(true);
        await setup.RunTestCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SnapAsync(window, directory, "08f-Setup-test-result").ConfigureAwait(true);
        setup.NextCommand.Execute(null);
        await SnapAsync(window, directory, "08g-Setup-done").ConfigureAwait(true);
        await setup.FinishCommand.ExecuteAsync(null).ConfigureAwait(true);

        // A game profile with a few changes (portable test data folder, so this is throwaway).
        var profiles = viewModel.Profiles;
        viewModel.CurrentPage = Page.Profiles;
        await profiles.NewProfileCommand.ExecuteAsync(null).ConfigureAwait(true);
        profiles.AddRunningAppCommand.Execute("r5apex.exe");
        profiles.Name = "Apex Legends";
        foreach (var (label, value) in new[] { ("Clip length", "60"), ("Resolution", "2560x1440"), ("Microphone", "off"), ("Overlay corner", "BottomLeft") })
        {
            var row = profiles.Rows.First(r => r.Label == label);
            row.Selected = row.Options.First(o => o.Value == value);
        }
        await SnapAsync(window, directory, "05a-Profiles-editing").ConfigureAwait(true);
        await profiles.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SnapAsync(window, directory, "05b-Profiles-saved").ConfigureAwait(true);
        try
        {
            await CheckProfileOverlaysAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "profile-overlays-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }
        viewModel.CurrentPage = Page.Home;
        await SnapAsync(window, directory, "00a-Home-profile").ConfigureAwait(true);
        // Pick it by hand: the engine restarts replay at 1440p, Settings says a profile is on.
        var home = viewModel.Home;
        home.SelectedProfileOption = home.ProfileOptions.First(o => o.Label == "Apex Legends");
        await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(true);
        await SnapAsync(window, directory, "00b-Home-profile-picked").ConfigureAwait(true);
        viewModel.CurrentPage = Page.Settings;
        await SnapAsync(window, directory, "06a-Settings-profile-note").ConfigureAwait(true);
        viewModel.CurrentPage = Page.Diagnostics;
        viewModel.Diagnostics.Refresh();
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        await SnapAsync(window, directory, "07a-Diagnostics-profile").ConfigureAwait(true);
        viewModel.CurrentPage = Page.Guide;
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        await SnapAsync(window, directory, "16a-Guide-start").ConfigureAwait(true);
        viewModel.Guide.Search = "whisper model";
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        await SnapAsync(window, directory, "16b-Guide-search").ConfigureAwait(true);
        viewModel.Guide.Search = "";
        viewModel.Guide.OpenCommand.Execute("shortcuts");
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        await SnapAsync(window, directory, "16c-Guide-shortcuts").ConfigureAwait(true);

        // Settings: a long-named app track with its own volume, and a one-key shortcut's warning.
        viewModel.CurrentPage = Page.Settings;
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        var settingsPage = viewModel.Settings;
        var longApp = new Option("[chrome.exe]: Ranked highlights compilation - Season 12 finals, all the best plays - YouTube - Google Chrome", "snap:Chrome_WidgetWin_1:chrome.exe");
        settingsPage.AppWindows.Add(longApp);
        settingsPage.AppTracks.Add(new AppTrackSlot(settingsPage.AppTracks.Count + 1) { Window = longApp, Volume = 65 });
        settingsPage.HotkeySave = "End";
        await Task.Delay(TimeSpan.FromMilliseconds(300)).ConfigureAwait(true);
        void ScrollToText(string text)
        {
            var target = FindChildren<System.Windows.Controls.TextBlock>(window).FirstOrDefault(t => t.Text == text);
            if (target is null)
                return;
            if (FindAncestor<System.Windows.Controls.ScrollViewer>(target) is { } scroller)
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + target.TranslatePoint(new Point(0, 0), scroller).Y - 60);
        }
        // The app tracks live in the Audio card's collapsed Advanced expander, which
        // isn't in the visual tree until opened.
        if (FindChildren<System.Windows.Controls.TextBlock>(window).FirstOrDefault(t => t.Text == "Audio") is { } audioTitle
            && audioTitle.Parent is System.Windows.Controls.Panel audioCard)
        {
            foreach (var expander in audioCard.Children.OfType<System.Windows.Controls.Expander>())
                expander.IsExpanded = true;
            window.UpdateLayout();
        }
        ScrollToText("Separate app tracks");
        await Task.Delay(TimeSpan.FromMilliseconds(400)).ConfigureAwait(true);
        await SnapAsync(window, directory, "06b-Settings-app-tracks").ConfigureAwait(true);
        ScrollToText("Shortcuts");
        await Task.Delay(TimeSpan.FromMilliseconds(400)).ConfigureAwait(true);
        await SnapAsync(window, directory, "06c-Settings-shortcut-warning").ConfigureAwait(true);
        settingsPage.RevertCommand.Execute(null);
        // Proof the profile reached the encoder: save a clip and record its size.
        await home.SaveClipCommand.ExecuteAsync(null).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        var newest = viewModel.Library.Items.Select(i => i.Record).OrderByDescending(r => r.CreatedUtc).FirstOrDefault();
        await File.WriteAllTextAsync(Path.Combine(directory, "profile-clip.txt"),
            newest is null ? "no clip" : $"{newest.Width}x{newest.Height} {newest.DurationSeconds:0.0}s").ConfigureAwait(true);
        home.SelectedProfileOption = home.ProfileOptions[0];
        await Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(true);

        // Populated states that a fresh page visit doesn't show.
        var library = viewModel.Library;
        if (library.Items.Count > 0)
        {
            var first = library.Items[0];
            viewModel.CurrentPage = Page.Clips;
            library.Selected = first;
            await SnapAsync(window, directory, "10-Library-selected").ConfigureAwait(true);

            library.IsGridView = false;
            await SnapAsync(window, directory, "11-Library-list").ConfigureAwait(true);
            library.IsGridView = true;

            viewModel.Editor.Load(first.Record);
            viewModel.CurrentPage = Page.Editor;
            await SnapAsync(window, directory, "12-Editor-clip").ConfigureAwait(true);

            // Montage with a split, then the same edit reframed to 9:16 with a safe-zone guide.
            var editor = viewModel.Editor;
            editor.LoadClips(library.Items.Where(i => i.IsVideo && !i.IsMissing).Take(3).Select(i => i.Record).ToList());
            editor.Seek(editor.Timeline.Duration / 5);
            editor.SplitCommand.Execute(null);
            await SnapAsync(window, directory, "13-Editor-montage").ConfigureAwait(true);
            await SnapStage2Async(window, directory, editor).ConfigureAwait(true);

            editor.SetShapeCommand.Execute(ClipForge.Core.Editing.CanvasShape.Vertical);
            editor.SafeZone = editor.SafeZoneOptions[0];
            await SnapAsync(window, directory, "14-Editor-vertical").ConfigureAwait(true);
            editor.CloseProjectCommand.Execute(null);
            await SnapAsync(window, directory, "15-Editor-start").ConfigureAwait(true);
        }

        try
        {
            await SnapEverydayAsync(window, viewModel, directory).ConfigureAwait(true);
            await SnapScenesAsync(window, viewModel, directory, []).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "everyday-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }

        try
        {
            await SnapLayoutsAsync(window, viewModel, directory).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "layout-check.txt"), "FAILED: " + ex).ConfigureAwait(true);
        }
        viewModel.CurrentPage = Page.Home;
    }

    /// <summary>
    /// Tags on several clips, the Library's date and tag filters, a smaller copy while it's made and when it's done,
    /// Copy file, shortcut boxes, the second save shortcut's length, and settings backup and restore.
    /// Results: everyday-check.txt. Start with Windows isn't touched: it's the one setting outside the throwaway folder.
    /// </summary>
    private static async Task SnapEverydayAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var report = new System.Collections.Generic.List<string>();
        var library = viewModel.Library;
        viewModel.CurrentPage = Page.Clips;
        await library.RefreshAsync().ConfigureAwait(true);
        var videos = library.Items.Where(i => i.IsVideo && !i.IsMissing).ToList();

        // Tags: one tag on every clip, one on some, one on none of the selected.
        services.Clips.ChangeTags(videos.Select(v => v.Id).ToList(), ["keep"], []);
        services.Clips.ChangeTags([videos[0].Id], ["clutch"], []);
        services.Clips.ChangeTags([videos[^1].Id], ["funny", "with friends"], []);
        await library.RefreshAsync().ConfigureAwait(true);
        var picked = library.Items.Where(i => i.Id == videos[0].Id || i.Id == videos[1].Id).ToList();
        var tags = new Views.TagsDialog(TagChoice.For(picked.Select(p => p.Record.Tags).ToList(), services.Clips.ListTags()), picked.Count) { Owner = window };
        tags.Show();
        await SnapAsync(tags, directory, "10g-Library-tags").ConfigureAwait(true);
        report.Add("tags dialog: " + string.Join(", ", tags.Choices.Select(c => $"{c.Name}={c.IsChecked?.ToString() ?? "some"}")));
        tags.Close();

        library.SelectedTag = "clutch";
        library.Dates = DateFilter.Custom;
        library.DateFrom = new DateTime(2026, 12, 1).ToString("d", System.Globalization.CultureInfo.CurrentCulture);
        library.DateTo = "someday";
        await SnapAsync(window, directory, "10h-Library-filters").ConfigureAwait(true);
        report.Add($"filters: {library.Items.Count} of {videos.Count} clips; date problem '{library.DateProblem}'");
        library.ClearFiltersCommand.Execute(null);
        await library.RefreshAsync().ConfigureAwait(true);
        report.Add($"cleared: {library.Items.Count} clips, filters on {library.HasFilters}");

        // A smaller copy of the biggest clip, through the same command as the menu.
        var big = library.Items.Where(i => i.IsVideo && !i.IsMissing).OrderByDescending(i => i.Record.SizeBytes).First();
        var share = services.Share;
        library.MakeCopy(big, 10);
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        var blocked = !library.CanMakeCopy;
        await SnapAsync(window, directory, "10i-Library-smaller-copy").ConfigureAwait(true);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (share.IsRunning && watch.Elapsed < TimeSpan.FromMinutes(2))
            await Task.Delay(250).ConfigureAwait(true);
        await SnapAsync(window, directory, "10j-Library-smaller-copy-done").ConfigureAwait(true);
        var copy = share.ResultPath is { } made ? services.Clips.GetByPath(made) : null;
        report.Add($"smaller copy: from {big.Record.SizeBytes:N0} to {(share.ResultPath is { } p ? new FileInfo(p).Length : 0):N0} bytes; in library {copy is not null}, linked {copy?.ParentId == big.Id}; second one blocked meanwhile {blocked}; '{share.Message}'");

        // The clipboard belongs to the user: only used when what's on it can be put back.
        if (Clipboard.ContainsText() || Clipboard.GetDataObject()?.GetFormats().Length is null or 0)
        {
            var before = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            await library.CopyFileCommand.ExecuteAsync(big).ConfigureAwait(true);
            var files = Clipboard.GetFileDropList();
            report.Add($"copy file: {files.Count} on the clipboard, right name {files.Count == 1 && Path.GetFileName(files[0]) == Path.GetFileName(big.Record.FilePath)}, sound tracks {(files.Count == 1 && services.Media is { } tools ? (await tools.ProbeAsync(files[0]!).ConfigureAwait(true)).AudioStreamCount : -1)}; '{library.Summary}'");
            if (before is null)
                Clipboard.Clear();
            else
                Clipboard.SetText(before);
        }
        else
        {
            report.Add("copy file: skipped, the clipboard holds something that can't be put back");
        }
        share.DismissCommand.Execute(null);

        // Shortcut boxes turn the global shortcuts off while they have focus.
        viewModel.CurrentPage = Page.Settings;
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        var boxes = FindChildren<System.Windows.Controls.TextBox>(window).Where(Views.HotkeyCapture.GetIsShortcutBox).ToList();
        var focused = boxes.Count > 0 && boxes[0].Focus() && boxes[0].IsKeyboardFocused;
        var during = services.Hotkeys.RegisteredCount;
        System.Windows.Input.Keyboard.ClearFocus();
        report.Add($"shortcut boxes {boxes.Count}; focused {focused}; shortcuts on while focused {during}, after {services.Hotkeys.RegisteredCount}");

        // The second shortcut: memory grows to hold the longer clip, and it saves its own length.
        var settings = viewModel.Settings;
        settings.HotkeySaveSecond = "Ctrl+Alt+F6";
        settings.SecondClipSeconds = 5;
        await settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await Task.Delay(TimeSpan.FromSeconds(7)).ConfigureAwait(true);
        var actions = new ClipActions(services);
        await Task.WhenAll(actions.SaveClipAsync(), actions.SaveSecondClipAsync()).ConfigureAwait(true);
        var saved = services.Clips.All().Where(c => c.Kind == ClipForge.Core.Library.ClipKind.Clip).OrderByDescending(c => c.CreatedUtc).Take(2).ToList();
        report.Add($"two shortcuts at once: {string.Join(" and ", saved.Select(c => $"{c.DurationSeconds:0.0} s"))}; saved shortcut '{services.GlobalSettings.Hotkeys.SaveReplaySecond}'");

        // Backup, change, restore.
        var backup = Path.Combine(Path.GetTempPath(), "clipforge-snapshot-backup.json");
        settings.WriteBackup(backup);
        var profileCount = services.Profiles.Count;
        settings.ClipSeconds = 77;
        settings.HotkeySaveSecond = "";
        await settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        foreach (var profile in services.Profiles.ToList())
            await services.DeleteProfileAsync(profile).ConfigureAwait(true);
        await settings.RestoreAsync(ClipForge.Core.Settings.SettingsBackup.Read(backup)).ConfigureAwait(true);
        File.Delete(backup);
        report.Add($"restore: clip length {services.GlobalSettings.Replay.ClipSeconds}, shortcut '{services.GlobalSettings.Hotkeys.SaveReplaySecond}', profiles {services.Profiles.Count} of {profileCount}, safety copies {Directory.GetFiles(services.Paths.BackupDirectory).Length}; '{settings.Message}'");
        settings.HotkeySaveSecond = "";
        await settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);

        await File.WriteAllTextAsync(Path.Combine(directory, "everyday-check.txt"), string.Join(Environment.NewLine, report)).ConfigureAwait(true);
    }

    /// <summary>
    /// The looks a single pass at the default size doesn't show: the smallest and a
    /// large window, every Settings card with Advanced open, a dialog, a menu, the
    /// overlay's messages, replay turned off, and the simple layout switched on and
    /// off through Settings, as a user would. Results: layout-check.txt.
    /// </summary>
    private static async Task SnapLayoutsAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var (width, height) = (window.Width, window.Height);
        var editor = viewModel.Editor;
        var videos = viewModel.Library.Items.Where(i => i.IsVideo && !i.IsMissing).Take(2).Select(i => i.Record).ToList();
        if (videos.Count > 0)
            editor.LoadClips(videos);

        foreach (var (w, h) in new[] { (window.MinWidth, window.MinHeight), (1600d, 1000d) })
        {
            (window.Width, window.Height) = (w, h);
            foreach (var page in new[] { Page.Home, Page.Preview, Page.Clips, Page.Sessions, Page.Editor, Page.Markup, Page.Profiles, Page.Settings, Page.Setup })
            {
                viewModel.CurrentPage = page;
                if (page == Page.Clips && viewModel.Library.Items.Count > 0)
                    viewModel.Library.Selected = viewModel.Library.Items[0];
                await SnapAsync(window, directory, $"20-{w:0}-{page}").ConfigureAwait(true);
            }
        }
        (window.Width, window.Height) = (width, height);

        // Settings, one picture per card, with every Advanced part open.
        viewModel.CurrentPage = Page.Settings;
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        var settingsView = FindChild<Views.SettingsView>(window)!;
        foreach (var expander in FindChildren<System.Windows.Controls.Expander>(settingsView).ToList())
            expander.IsExpanded = true;
        window.UpdateLayout();
        var sections = settingsView.Sections.Children.OfType<System.Windows.Controls.RadioButton>().ToList();
        var followed = 0;
        for (var i = 0; i < sections.Count; i++)
        {
            sections[i].IsChecked = true;
            window.UpdateLayout();
            followed += sections[i].IsChecked == true ? 1 : 0;
            await SnapAsync(window, directory, $"21-Settings-{i:D2}-{sections[i].Content}").ConfigureAwait(true);
        }

        // Things that live in their own windows: shown for real, rendered one by one.
        var dialog = new Views.AppDialog("Delete \"Apex Legends 2026-12-10 19-02-41\"?", "It goes to the Recycle Bin.\n\n1 protected item will be kept.", "Delete", "Cancel", destructive: true) { Owner = window };
        dialog.Show();
        await SnapAsync(dialog, directory, "22-Dialog").ConfigureAwait(true);
        var safeFocus = dialog.CancelButton.IsFocused;
        dialog.Close();

        viewModel.CurrentPage = Page.Clips;
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        var menuWorks = "no clip";
        if (FindChildren<System.Windows.Controls.Button>(window).FirstOrDefault(b => b.ContextMenu is not null && b.IsVisible) is { } more)
        {
            more.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            var items = more.ContextMenu.Items.OfType<System.Windows.Controls.MenuItem>().ToList();
            SaveElement(more.ContextMenu, window.Background, Path.Combine(directory, "23-Menu.png"));
            var submenu = items.First(m => m.HasItems);
            submenu.IsSubmenuOpen = true;
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            // The sizes are numbers, and the menu makes an entry for each when it opens.
            var sizes = submenu.Items.Cast<object>().Select(size => (System.Windows.Controls.MenuItem)submenu.ItemContainerGenerator.ContainerFromItem(size)).ToList();
            if (VisualTreeHelper.GetParent(sizes[0]) is FrameworkElement sizeList)
                SaveElement(sizeList, window.Background, Path.Combine(directory, "23a-Menu-sizes.png"));
            var actionItems = items.Where(m => !m.HasItems).ToList(); // the sizes share one click handler instead of having commands
            menuWorks = $"{actionItems.Count(m => m.Command is not null && m.CommandParameter is ClipItemViewModel)} of {actionItems.Count} items ready";
            more.ContextMenu.IsOpen = false;
        }

        var overlay = new OverlayWindow();
        overlay.ApplySettings(new ClipForge.Core.Settings.OverlaySettings { Enabled = true });
        overlay.SetStatus("Replay on  ·  Mic on", live: true);
        foreach (var (kind, text) in new[] { (ToastKind.Success, "Clip saved"), (ToastKind.Info, "Mic muted"), (ToastKind.Warning, "No game sound. Check Settings > Audio."), (ToastKind.Error, "Couldn't save that clip. Your drive is full.") })
        {
            overlay.ShowToast(text, kind, TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromMilliseconds(400)).ConfigureAwait(true);
            SaveElement(overlay, Brushes.SkyBlue, Path.Combine(directory, $"24-Overlay-{kind}.png"));
        }
        overlay.Close();

        if (viewModel.Home.IsReplayActive)
        {
            viewModel.CurrentPage = Page.Home;
            await viewModel.Home.ToggleReplayCommand.ExecuteAsync(null).ConfigureAwait(true);
            await SnapAsync(window, directory, "25-Home-replay-off").ConfigureAwait(true);
            await viewModel.Home.ToggleReplayCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        var moved = await MotionCheckAsync(window, viewModel).ConfigureAwait(true);

        // The simple layout, through the same Save a user presses.
        async Task<string> SetSimple(bool simple)
        {
            viewModel.CurrentPage = Page.Settings;
            var before = window.Content;
            viewModel.Settings.SimpleLayout = simple;
            await viewModel.Settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            return $"simple {simple}: saved {services.GlobalSettings.General.SimpleLayout == simple}; loaded {Themes.ThemeManager.IsSimple == simple}; page rebuilt {!ReferenceEquals(before, window.Content)}; still on {viewModel.CurrentPage}";
        }
        var on = await SetSimple(true).ConfigureAwait(true);
        var still = await MotionCheckAsync(window, viewModel).ConfigureAwait(true);
        foreach (var page in Enum.GetValues<Page>())
        {
            viewModel.CurrentPage = page;
            await SnapAsync(window, directory, $"30-Simple-{(int)page:D2}-{page}").ConfigureAwait(true);
        }
        var off = await SetSimple(false).ConfigureAwait(true);
        viewModel.CurrentPage = Page.Home;
        await SnapAsync(window, directory, "31-Full-again").ConfigureAwait(true);
        if (editor.HasProject)
            editor.CloseProjectCommand.Execute(null);

        await File.WriteAllTextAsync(Path.Combine(directory, "layout-check.txt"), string.Join(Environment.NewLine,
            on, off, $"settings sections {sections.Count}, stayed on the picked one {followed}", $"dialog starts on the safe button {safeFocus}", $"clip menu: {menuWorks}", "motion, full layout: " + moved, "motion, simple layout (none expected): " + still)).ConfigureAwait(true);
    }

    /// <summary>
    /// Samples a page change and a Settings jump while they run. In the full layout
    /// some samples must be in between; either way the end state must be exact.
    /// </summary>
    private static async Task<string> MotionCheckAsync(Window window, MainViewModel viewModel)
    {
        async Task<System.Collections.Generic.List<double>> SampleAsync(Func<double> read)
        {
            var samples = new System.Collections.Generic.List<double>();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < 700)
            {
                samples.Add(read());
                await Task.Delay(10).ConfigureAwait(true);
            }
            return samples;
        }

        viewModel.CurrentPage = Page.Home;
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        viewModel.CurrentPage = Page.Settings;
        window.UpdateLayout();
        var view = FindChild<Views.SettingsView>(window)!;
        var fade = await SampleAsync(() => view.Opacity).ConfigureAwait(true);

        var sections = view.Sections.Children.OfType<System.Windows.Controls.RadioButton>().ToList();
        var start = view.Scroller.VerticalOffset;
        sections[3].IsChecked = true;
        sections[6].IsChecked = true; // a second pick before the first arrives
        var scroll = await SampleAsync(() => view.Scroller.VerticalOffset).ConfigureAwait(true);
        return $"page fade starts at {fade[0]:0.##}, in between {fade.Count(o => o is > 0 and < 1)}, ends at {fade[^1]}; "
            + $"jump in between {scroll.Count(o => o != start && o != scroll[^1])}, moved {scroll[^1] != start}, on the picked section {sections[6].IsChecked == true}";
    }

    /// <summary>
    /// Stage-2 editor scenes: a transition, music on a lane, a keyed overlay, and
    /// the Media / Transition / Overlay panels. Media comes from the folder the
    /// snapshot script passes in CLIPFORGE_SNAPSHOT_MEDIA; skipped without it.
    /// </summary>
    private static async Task PlaybackCheckAsync(Window window, string directory, EditorViewModel editor)
    {
        var view = FindChild<Views.EditorView>(window);
        var log = new System.Text.StringBuilder();
        async Task Play(string label)
        {
            editor.Seek(Ticks.PerSecond);
            editor.IsPlaying = true;
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(600).ConfigureAwait(true);
                log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{DateTime.Now:HH:mm:ss.f} {label}: playing={editor.IsPlaying} {view?.DescribePlayback()}");
            }
            editor.IsPlaying = false;
        }
        await Play("before");
        await editor.RenderPreviewCommand.ExecuteAsync(null).ConfigureAwait(true);
        await Task.Delay(1500).ConfigureAwait(true);
        log.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"watching: {editor.IsWatchingPreview} {view?.DescribePlayback()}");
        editor.ClosePreview();
        await Play("after-preview");
        if (editor.Timeline.Overlays.Count > 0)
            editor.Inspect(editor.Timeline.Overlays[0].Id);
        editor.Inspect(editor.Timeline.Clips[0].Id);
        await Play("after-overlay");
        File.WriteAllText(System.IO.Path.Combine(directory, "playback-check.txt"), log.ToString());
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;
            if (FindChild<T>(child) is { } nested)
                return nested;
        }
        return null;
    }

    private static readonly string[] SnapshotMediaFiles = ["logo.png", "spin.gif", "music.mp3"];

    private static async Task SnapStage2Async(Window window, string directory, EditorViewModel editor)
    {
        var mediaFolder = Environment.GetEnvironmentVariable("CLIPFORGE_SNAPSHOT_MEDIA");
        if (string.IsNullOrEmpty(mediaFolder) || !System.IO.Directory.Exists(mediaFolder))
            return;
        var files = SnapshotMediaFiles.Select(f => System.IO.Path.Combine(mediaFolder, f)).ToList();
        await editor.ImportAsync(files).ConfigureAwait(true);
        editor.InspectorTab = InspectorTab.Media;
        await SnapAsync(window, directory, "13a-Editor-media").ConfigureAwait(true);

        editor.Seek(0);
        if (editor.MediaBin.FirstOrDefault(m => m.Name == "music") is { } music)
            editor.AddToTimelineCommand.Execute(music);
        editor.Seek(editor.Timeline.Duration / 3);
        if (editor.MediaBin.FirstOrDefault(m => m.Name == "spin") is { } gif)
            editor.AddAsOverlayCommand.Execute(gif);
        editor.Seek(editor.Timeline.Duration / 5);
        editor.AddTransitionCommand.Execute(null);
        await SnapAsync(window, directory, "13b-Editor-transition").ConfigureAwait(true);

        if (Environment.GetEnvironmentVariable("CLIPFORGE_SNAPSHOT_DEBUGAUDIO") == "1")
            await PlaybackCheckAsync(window, directory, editor).ConfigureAwait(true);

        // Opt-in audio check, audible on the speakers: CLIPFORGE_SNAPSHOT_AUDIOCHECK=1 plays 3 s
        // with the clips' own sound muted, so what you hear is the music track; "both" keeps A1 on.
        if (Environment.GetEnvironmentVariable("CLIPFORGE_SNAPSHOT_AUDIOCHECK") is "1" or "both")
        {
            editor.AudioMuted = Environment.GetEnvironmentVariable("CLIPFORGE_SNAPSHOT_AUDIOCHECK") == "1";
            editor.Seek(Ticks.PerSecond);
            editor.IsPlaying = true;
            await Task.Delay(3000).ConfigureAwait(true);
            editor.IsPlaying = false;
            editor.AudioMuted = false;
        }

        editor.Seek(editor.Timeline.Duration / 10);
        if (editor.MediaBin.FirstOrDefault(m => m.Name == "logo") is { } logo)
            editor.AddAsOverlayCommand.Execute(logo);
        editor.InspectorTab = InspectorTab.Clip;
        editor.ChromaEnabled = true;
        editor.OverlayOpacity = 80;
        editor.OverlayAnimateIn = AnimationChoice.For(ItemAnimation.SlideLeft);
        await SnapAsync(window, directory, "13c-Editor-overlay").ConfigureAwait(true);

        await SnapStage3Async(window, directory, editor).ConfigureAwait(true);
        await SnapKeyframesAsync(window, directory, editor).ConfigureAwait(true);
    }

    /// <summary>
    /// Keyframes: the title from stage 3 slides right and grows, and the first
    /// clip zooms in. Snaps the Text tab and the Clip tab mid-move (diamonds on
    /// the timeline and in the inspector), then renders a quick preview as
    /// 13j-keyframes.mp4 so frames can be checked against the live preview.
    /// </summary>
    private static async Task SnapKeyframesAsync(Window window, string directory, EditorViewModel editor)
    {
        var text = editor.Timeline.Texts[0];
        editor.SelectClips([text.Id]);
        editor.Seek(text.Start + Ticks.PerSecond / 5);
        editor.KeyX.ToggleCommand.Execute(null);
        editor.KeySize.ToggleCommand.Execute(null);
        editor.Seek(text.Start + Ticks.PerSecond * 2);
        editor.TextX = 72;
        editor.TextSize = 11;
        editor.Seek(text.Start + Ticks.PerSecond);
        await SnapAsync(window, directory, "13h-Editor-keyframes").ConfigureAwait(true);

        var clip = editor.Timeline.Clips[0];
        editor.SelectClips([clip.Id]);
        editor.InspectorTab = InspectorTab.Clip;
        editor.Seek(Ticks.PerSecond / 2);
        editor.KeyZoom.ToggleCommand.Execute(null);
        editor.Seek(Ticks.PerSecond * 5 / 2);
        editor.ClipZoom = 180;
        editor.ClipPanX = 60;
        editor.Seek(Ticks.PerSecond * 3 / 2);
        await Task.Delay(SettleDelay).ConfigureAwait(true);
        ScrollIntoView(window, "Position");
        await SnapAsync(window, directory, "13i-Editor-clip-keyframes").ConfigureAwait(true);

        editor.Seek(text.Start + Ticks.PerSecond);
        await editor.RenderPreviewCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (editor.PreviewVideo is { } rendered && File.Exists(rendered))
            File.Copy(rendered, Path.Combine(directory, "13j-keyframes.mp4"), overwrite: true);
        editor.ClosePreviewCommand.Execute(null);
    }

    /// <summary>
    /// Stage-3 scenes: a color look on the first clip, a title, and captions;
    /// also writes the text pictures the export would use to text\ for review.
    /// </summary>
    private static async Task SnapStage3Async(Window window, string directory, EditorViewModel editor)
    {
        editor.Seek(Ticks.PerSecond / 2);
        editor.SelectClips([editor.Timeline.Clips[0].Id]);
        editor.InspectorTab = InspectorTab.Clip;
        editor.ApplyColorPresetCommand.Execute(editor.ColorPresetChoices.First(c => c.Name == "Black and white"));
        editor.Seek(Ticks.PerSecond * 3 / 2);
        await Task.Delay(SettleDelay).ConfigureAwait(true);
        ScrollIntoView(window, "Color");
        await SnapAsync(window, directory, "13d-Editor-color").ConfigureAwait(true);

        editor.Seek(Ticks.PerSecond);
        editor.AddTextCommand.Execute(null);
        editor.TextContent = "Clutch 1v3";
        editor.TextColor = "FFD23F";
        editor.TextOutline = 10;
        editor.Seek(Ticks.PerSecond * 3 / 2);
        editor.AddCaptionCommand.Execute(null);
        editor.CaptionText = "no way that just happened";
        editor.Seek(Ticks.PerSecond * 3 / 2 + 300_000);
        await SnapAsync(window, directory, "13e-Editor-text").ConfigureAwait(true);

        editor.SelectClips([editor.Timeline.Captions[0].Id]);
        await SnapAsync(window, directory, "13f-Editor-caption").ConfigureAwait(true);
        ClipForge.App.Editor.TextPictures.Prepare(editor.Timeline, Path.Combine(directory, "text"));

        // A real quick render around the playhead, through the same path as the toolbar
        // button (text pictures + ffmpeg), kept as 13g-render.mp4 for frame checks.
        await editor.RenderPreviewCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (editor.PreviewVideo is { } rendered && File.Exists(rendered))
            File.Copy(rendered, Path.Combine(directory, "13g-render.mp4"), overwrite: true);
        editor.ClosePreviewCommand.Execute(null);
    }

    /// <summary>Scrolls the first visible section heading with this text into view (inspector panels are taller than the window).</summary>
    private static void ScrollIntoView(DependencyObject root, string heading)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.TextBlock { Text: var text, IsVisible: true } block && text == heading)
            {
                block.BringIntoView(new Rect(0, 0, 1, 300));
                return;
            }
            ScrollIntoView(child, heading);
        }
    }

    /// <summary>
    /// Library at scale: 3,000 extra rows (flagged Missing, so the presence
    /// check doesn't rewrite them; all share one real thumbnail) shown in the
    /// grid. Records how long the refresh and first layout take and how many
    /// cards exist, which must stay near one screenful, not 3,000. Then
    /// scrolls to the end and checks the last card is reachable. The rows are
    /// removed afterwards. Results: library-scale-check.txt.
    /// </summary>
    private static async Task SnapLargeLibraryAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var thumbnail = services.Clips.All().FirstOrDefault(r => File.Exists(r.ThumbnailPath))?.ThumbnailPath ?? "";
        const int extra = 3000;
        var ids = new System.Collections.Generic.List<string>(extra);
        var now = DateTime.UtcNow;
        for (var i = 0; i < extra; i++)
        {
            var id = $"scale-{i:D4}";
            ids.Add(id);
            services.Clips.Upsert(new ClipForge.Core.Library.ClipRecord
            {
                Id = id,
                FilePath = Path.Combine(services.LibraryRoot, "Scale Test", $"clip {i:D4}.mp4"),
                Title = $"clip {i:D4}",
                Game = "Scale Test",
                CreatedUtc = now.AddMinutes(-i),
                DurationSeconds = 30,
                ThumbnailPath = thumbnail,
                Status = ClipForge.Core.Library.ClipStatus.Missing,
            });
        }
        try
        {
            var library = viewModel.Library;
            viewModel.CurrentPage = Page.Clips;
            library.IsGridView = true;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await library.RefreshAsync().ConfigureAwait(true);
            window.UpdateLayout();
            var refreshMs = watch.ElapsedMilliseconds;
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true); // thumbnails arrive
            var view = FindChild<Views.LibraryView>(window)!;
            int Cards() => CountChildren<System.Windows.Controls.ListBoxItem>(view);
            var cards = Cards();
            await SnapAsync(window, directory, "10e-Library-3000").ConfigureAwait(true);

            var panel = FindChild<Views.VirtualizingWrapPanel>(view)!;
            panel.SetVerticalOffset(double.MaxValue);
            window.UpdateLayout();
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            var lastShown = FindChildren<System.Windows.Controls.ListBoxItem>(view).Any(c => ReferenceEquals(c.DataContext, library.Items[^1]));
            var cardsAtEnd = Cards();
            await SnapAsync(window, directory, "10f-Library-3000-end").ConfigureAwait(true);
            panel.SetVerticalOffset(0);

            await File.WriteAllTextAsync(Path.Combine(directory, "library-scale-check.txt"), string.Join(Environment.NewLine,
                $"items {library.Items.Count}; refresh + layout {refreshMs} ms",
                $"cards built at top {cards}; at end {cardsAtEnd} (should be about one screen, not {library.Items.Count})",
                $"last card reachable {lastShown}",
                $"summary: {library.Summary}")).ConfigureAwait(true);
        }
        finally
        {
            foreach (var id in ids)
                services.Clips.Delete(id);
            await viewModel.Library.RefreshAsync().ConfigureAwait(true);
        }
    }

    private static T? FindAncestor<T>(DependencyObject child) where T : DependencyObject
    {
        for (var node = VisualTreeHelper.GetParent(child); node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is T match)
                return match;
        }
        return null;
    }

    private static int CountChildren<T>(DependencyObject parent) where T : DependencyObject => FindChildren<T>(parent).Count();

    private static System.Collections.Generic.IEnumerable<T> FindChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var nested in FindChildren<T>(child))
                yield return nested;
        }
    }

    /// <summary>
    /// Sessions page: a session whose recording exists (a copy of a seeded
    /// clip, in the throwaway library) with one bookmark, previewed; and one
    /// whose file is gone, which must be flagged and then removed by Library's
    /// own clean-up path. Deleting through the page asks with a message box,
    /// so that path is left to hands-on testing. Results: sessions-check.txt.
    /// </summary>
    private static async Task SnapSessionsAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var clip = services.Clips.All().FirstOrDefault(r => r.Kind == ClipForge.Core.Library.ClipKind.Clip && File.Exists(r.FilePath));
        if (clip is null)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "sessions-check.txt"), "no clip to build a session from").ConfigureAwait(true);
            return;
        }
        var folder = Path.Combine(services.LibraryRoot, "Sessions", "Snapshot Game");
        Directory.CreateDirectory(folder);
        var recording = Path.Combine(folder, "session" + Path.GetExtension(clip.FilePath));
        File.Copy(clip.FilePath, recording, overwrite: true);
        var started = DateTime.UtcNow.AddHours(-2);
        services.Sessions.Start(new ClipForge.Core.Library.SessionRecord("snap-ok", recording, "Snapshot Game", started, started.AddMinutes(30), ClipForge.Core.Library.SessionStatus.Completed));
        services.Sessions.Finish("snap-ok", started.AddMinutes(30), ClipForge.Core.Library.SessionStatus.Completed);
        services.Sessions.AddBookmark(new ClipForge.Core.Library.BookmarkRecord("snap-b1", "snap-ok", Math.Min(5, Math.Max(1, clip.DurationSeconds / 2)), started.AddSeconds(5), "Triple kill", ""));
        services.Sessions.Start(new ClipForge.Core.Library.SessionRecord("snap-gone", Path.Combine(folder, "deleted.mkv"), "Snapshot Game", started.AddHours(1), null, ClipForge.Core.Library.SessionStatus.Completed));
        services.Sessions.Finish("snap-gone", started.AddHours(1).AddMinutes(10), ClipForge.Core.Library.SessionStatus.Completed);

        var sessions = viewModel.Sessions;
        viewModel.CurrentPage = Page.Sessions;
        var gone = sessions.Sessions.First(s => s.Session.Id == "snap-gone");
        sessions.Selected = gone;
        await SnapAsync(window, directory, "03a-Sessions-missing").ConfigureAwait(true);

        sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "snap-ok");
        await sessions.PreviewCommand.ExecuteAsync(sessions.Bookmarks[0]).ConfigureAwait(true);
        var previewed = sessions.PreviewPath is { } path && File.Exists(path) && new FileInfo(path).Length > 0;
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true); // let the player show a frame
        await SnapAsync(window, directory, "03b-Sessions-preview").ConfigureAwait(true);

        // The whole recording (the snapshot clip has several sound tracks, so this is the playable copy).
        await sessions.WatchRecordingCommand.ExecuteAsync(null).ConfigureAwait(true);
        var watching = sessions.PreviewPath is { } whole && File.Exists(whole);
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        await SnapAsync(window, directory, "03c-Sessions-recording").ConfigureAwait(true);

        // Full screen and back: F opens the player's own window, Esc returns it to the page.
        var player = FindChild<Views.ClipPlayer>(window)!;
        var fHandled = player.HandleKey(System.Windows.Input.Key.F);
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true); // past the re-seek after the resize
        var fullWindow = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.Title == "ClipForge player");
        if (fullWindow is not null)
            await SnapAsync(fullWindow, directory, "03d-Player-fullscreen").ConfigureAwait(true);
        // In full screen the volume slider must sit right next to the mute button, and M must move it.
        var gap = player.VolumeSlider.TranslatePoint(new Point(0, 0), player.MuteButton).X - player.MuteButton.ActualWidth;
        var volumeBefore = player.VolumeSlider.Value;
        player.HandleKey(System.Windows.Input.Key.M);
        var mutedToZero = player.VolumeSlider.Value == 0;
        player.HandleKey(System.Windows.Input.Key.M);
        var restored = Math.Abs(player.VolumeSlider.Value - volumeBefore) < 0.001;
        player.HandleKey(System.Windows.Input.Key.Escape);
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
        var backOnPage = FindChild<System.Windows.Controls.MediaElement>(player) is not null
            && Application.Current.Windows.OfType<Window>().All(w => w.Title != "ClipForge player");

        // Loud moments: a generated recording, quiet tone with a loud burst at 40 s.
        var loudLine = "loud moments: no media tools";
        if (services.Media is { } media)
        {
            var loudFile = Path.Combine(folder, "loud.mp4");
            await media.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", "sine=f=440:d=60", "-f", "lavfi", "-i", "testsrc2=d=60:r=30:s=1280x720",
                "-af", "volume='if(between(t,40,42),1,0.05)':eval=frame", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", loudFile], default).ConfigureAwait(true);
            services.Sessions.Start(new ClipForge.Core.Library.SessionRecord("snap-loud", loudFile, "Snapshot Game", started.AddMinutes(40), null, ClipForge.Core.Library.SessionStatus.Completed));
            services.Sessions.Finish("snap-loud", started.AddMinutes(41), ClipForge.Core.Library.SessionStatus.Completed);
            sessions.Refresh();
            sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "snap-loud");
            await sessions.FindLoudMomentsCommand.ExecuteAsync(null).ConfigureAwait(true);
            var found = sessions.Suggestions.Select(x => x.Bookmark.OffsetSeconds).ToList();
            // Sensitivity: the burst is ~26 dB louder, so "only the loudest" (20) still finds it; re-ranked from memory.
            var before = sessions.SelectedLoudness;
            sessions.SelectedLoudness = ViewModels.SessionsViewModel.LoudnessChoices[^1];
            var strictCount = sessions.Suggestions.Count;
            var strictListened = sessions.IsListening;
            sessions.SelectedLoudness = before;
            await SnapAsync(window, directory, "03e-Sessions-loud-moments").ConfigureAwait(true);
            var kept = false;
            if (sessions.Suggestions.Count > 0)
            {
                sessions.KeepAsBookmarkCommand.Execute(sessions.Suggestions[0]);
                kept = sessions.Suggestions.Count == 0 && services.Sessions.Bookmarks("snap-loud").Count == 1;
            }
            // Switching away and back shows the remembered result without listening again.
            sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "snap-ok");
            sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "snap-loud");
            var remembered = !sessions.IsListening && sessions.SuggestionStatus.Length > 0;
            loudLine = $"loud moments at [{string.Join(", ", found.Select(f => f.ToString("0", System.Globalization.CultureInfo.InvariantCulture)))}] (expect one near 40-42); status '{sessions.SuggestionStatus}'; kept as bookmark {kept}; remembered {remembered}; at 20 dB {strictCount} found without re-reading {!strictListened}";
            services.Sessions.Delete("snap-loud");
        }

        // Leaving the page stops the preview.
        viewModel.CurrentPage = Page.Home;
        var stopped = sessions.PreviewPath is null;

        // The repository delete the page uses, then a refresh: the row and its bookmarks go.
        services.Sessions.Delete("snap-gone");
        viewModel.CurrentPage = Page.Sessions;
        var removed = sessions.Sessions.All(s => s.Session.Id != "snap-gone");
        await File.WriteAllTextAsync(Path.Combine(directory, "sessions-check.txt"), string.Join(Environment.NewLine,
            $"missing flagged {gone.IsMissing}; label '{gone.RemoveLabel}'",
            $"preview made {previewed}: {sessions.PreviewStatus}",
            $"whole recording opened {watching}",
            $"full screen opened {fullWindow is not null}; back on the page after Esc {backOnPage} (F handled {fHandled})",
            $"full-screen volume slider gap from mute button {gap:0} px (small expected); mute to 0 {mutedToZero}; unmute restores {restored}",
            loudLine,
            $"preview stopped on leaving {stopped}",
            $"removed session gone from list {removed}")).ConfigureAwait(true);
        services.Sessions.Delete("snap-ok");
    }

    /// <summary>
    /// Transcription, end to end and offline: the Settings card off, then the
    /// development Tiny model added the way "Add a file" does (no network),
    /// chosen and saved; a spoken test clip (Windows TTS) transcribed from the
    /// Library pane; then a search that only matches what was said.
    /// Results: transcription-check.txt. Skipped without whisper-cli or the
    /// dev model (%LOCALAPPDATA%\ClipForge-dev\whisper-test\ggml-tiny.bin).
    /// </summary>
    private static async Task SnapTranscriptionAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services } || services.Media is not { } media)
            return;
        var check = Path.Combine(directory, "transcription-check.txt");
        var devTiny = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipForge-dev", "whisper-test", "ggml-tiny.bin");
        if (!services.Transcription.IsAvailable || !File.Exists(devTiny))
        {
            await File.WriteAllTextAsync(check, $"skipped: whisper-cli available {services.Transcription.IsAvailable}, dev model present {File.Exists(devTiny)}").ConfigureAwait(true);
            return;
        }

        async Task ShowCard(string name)
        {
            viewModel.CurrentPage = Page.Settings;
            await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true);
            var toggle = FindChildren<System.Windows.Controls.CheckBox>(window).FirstOrDefault(c => c.Name == "TranscriptionToggle");
            if (toggle is not null && FindAncestor<System.Windows.Controls.ScrollViewer>(toggle) is { } scroller)
            {
                var top = toggle.TranslatePoint(new Point(0, 0), scroller).Y;
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + top - 60);
            }
            await SnapAsync(window, directory, name).ConfigureAwait(true);
        }

        var settings = viewModel.Settings;
        await ShowCard("11a-Settings-transcription-off").ConfigureAwait(true);
        var blockedWhenOff = services.Transcription.Blocker;

        var tiny = await services.Transcription.Models.ImportAsync(devTiny).ConfigureAwait(true);
        services.Transcription.NotifyModelsChanged();
        settings.TranscriptionEnabled = true;
        settings.TranscriptionModelId = tiny.Id;
        settings.TranscriptionSource = ClipForge.Core.Transcription.TranscriptionSource.Everything;
        await settings.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        await ShowCard("11b-Settings-transcription-on").ConfigureAwait(true);

        // A spoken clip in the library.
        var wav = Path.Combine(Path.GetTempPath(), "clipforge-snap-speech.wav");
        var script = "Add-Type -AssemblyName System.Speech; $s = New-Object System.Speech.Synthesis.SpeechSynthesizer; " +
                     $"$s.SetOutputToWaveFile('{wav}'); $s.Speak('Nice. That was a clean triple kill. Push the left side now.'); $s.Dispose()";
        using (var speak = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell", ["-NoProfile", "-Command", script]) { UseShellExecute = false, CreateNoWindow = true })!)
            await speak.WaitForExitAsync().ConfigureAwait(true);
        var folder = Path.Combine(services.LibraryRoot, "Snapshot Game");
        Directory.CreateDirectory(folder);
        var clipPath = Path.Combine(folder, "spoken.mp4");
        await media.RunFfmpegAsync(["-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=30", "-i", wav,
            "-shortest", "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", clipPath], default).ConfigureAwait(true);
        var info = await media.ProbeAsync(clipPath).ConfigureAwait(true);
        var record = new ClipForge.Core.Library.ClipRecord
        {
            Id = "snap-spoken", FilePath = clipPath, Title = "Spoken test", Game = "Snapshot Game", CreatedUtc = DateTime.UtcNow,
            DurationSeconds = info.DurationSeconds, Width = info.Width, Height = info.Height, Fps = info.Fps, SizeBytes = info.SizeBytes,
            AudioTracks = info.AudioStreamCount, VideoCodec = info.VideoCodec,
        };
        services.Clips.Upsert(record);

        var library = viewModel.Library;
        viewModel.CurrentPage = Page.Clips;
        await library.ShowAsync(clipPath).ConfigureAwait(true);
        var canTranscribe = library.Transcript.CanTranscribe;
        await library.Transcript.TranscribeCommand.ExecuteAsync(null).ConfigureAwait(true);
        var lines = library.Transcript.Lines.Select(l => $"{l.Time} {l.Text}").ToList();
        FindChildren<System.Windows.Controls.Button>(window).FirstOrDefault(b => b.Name == "TranscribeButton")?.BringIntoView(new Rect(0, 0, 10, 400));
        await SnapAsync(window, directory, "11c-Library-transcript").ConfigureAwait(true);

        library.Search = "triple kill";
        await library.RefreshAsync().ConfigureAwait(true);
        var hit = library.Items.FirstOrDefault(i => i.Id == "snap-spoken");
        library.Selected = hit;
        await SnapAsync(window, directory, "11d-Library-search-said").ConfigureAwait(true);
        var marked = library.Transcript.Lines.Count(l => l.IsMatch);
        library.Search = "";

        await File.WriteAllTextAsync(check, string.Join(Environment.NewLine,
            $"blocked while off: '{blockedWhenOff}'",
            $"tiny added from file and installed {services.Transcription.Models.IsInstalled(tiny)}; chosen '{services.Settings.Transcription.ModelId}'",
            $"transcribe enabled {canTranscribe}; status '{library.Transcript.Status}'",
            $"lines: {string.Join(" | ", lines)}",
            $"search 'triple kill' found {hit is not null}; card says '{hit?.SaidSnippet}'; highlighted lines {marked}",
            $"footer '{library.Transcript.Footer}'")).ConfigureAwait(true);
        services.Clips.Delete("snap-spoken");
        services.NotifyLibraryChanged();
    }

    /// <summary>
    /// Drives the screenshot markup window with every tool, the way a mouse
    /// would (0..1 points), snaps it, then crops, turns and saves a copy.
    /// The saved file is checked pixel by pixel against the document:
    /// size after crop and turn, arrow colour at its middle, uniform blur
    /// blocks, and an unchanged original (hash). Results: annotate-check.txt.
    /// </summary>
    private static async Task SnapAnnotationAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var shot = services.Clips.All().FirstOrDefault(r => r.Kind == ClipForge.Core.Library.ClipKind.Screenshot && File.Exists(r.FilePath));
        if (shot is null)
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "annotate-check.txt"), "no screenshot to mark up").ConfigureAwait(true);
            return;
        }
        var originalHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(shot.FilePath).ConfigureAwait(true)));
        // Through the Mark up page, as the Library's Mark up button opens it.
        viewModel.CurrentPage = Page.Markup;
        await SnapAsync(window, directory, "10-Annotate-start").ConfigureAwait(true);
        if (!await viewModel.Markup.OpenAsync(shot).ConfigureAwait(true) || viewModel.Markup.Current is not { } markup)
            throw new InvalidOperationException("the screenshot didn't open");
        void Drag(MarkupTool tool, double x0, double y0, double x1, double y1, bool shift = false)
        {
            markup.Tool = tool;
            markup.PointerDown(new(x0, y0), shift);
            for (var i = 1; i <= 4; i++)
                markup.PointerMove(new(x0 + (x1 - x0) * i / 4, y0 + (y1 - y0) * i / 4 + (tool is MarkupTool.Pen or MarkupTool.Highlighter ? Math.Sin(i) * 0.03 : 0)), shift);
            markup.PointerUp();
        }
        Drag(MarkupTool.Arrow, 0.15, 0.75, 0.45, 0.45);
        markup.Color = AnnotateViewModel.Colors[1];
        Drag(MarkupTool.Box, 0.55, 0.15, 0.85, 0.4);
        markup.Color = AnnotateViewModel.Colors[2];
        Drag(MarkupTool.Ellipse, 0.6, 0.45, 0.75, 0.55, shift: true);
        markup.Color = AnnotateViewModel.Colors[3];
        Drag(MarkupTool.Line, 0.05, 0.92, 0.4, 0.9, shift: true);
        Drag(MarkupTool.Blur, 0.55, 0.62, 0.9, 0.9);
        markup.Color = AnnotateViewModel.Colors[0];
        Drag(MarkupTool.Pen, 0.1, 0.1, 0.3, 0.2);
        markup.Color = AnnotateViewModel.Colors[1];
        Drag(MarkupTool.Highlighter, 0.1, 0.25, 0.35, 0.25);
        markup.Color = AnnotateViewModel.Colors[4];
        markup.Tool = MarkupTool.Text;
        markup.PointerDown(new(0.12, 0.32), false);
        markup.EditorText = "clutch!";
        markup.CommitText();
        // Select the box and move it a little, as a drag with the Select tool would.
        var box = markup.Document.Marks.First(m => m.Tool == ClipForge.Core.Library.AnnotationTool.Box);
        markup.Tool = MarkupTool.Select;
        markup.PointerDown(new(box.Points[0].X + 0.05, box.Points[0].Y), false);
        markup.PointerMove(new(box.Points[0].X + 0.07, box.Points[0].Y + 0.02), false);
        markup.PointerUp();

        await SnapAsync(window, directory, "10a-Annotate").ConfigureAwait(true);

        // Undoing a mark must keep the zoom (it used to refit on every undo).
        markup.Zoom = 0.8;
        Drag(MarkupTool.Line, 0.2, 0.5, 0.3, 0.5);
        markup.UndoCommand.Execute(null);
        await Task.Delay(500).ConfigureAwait(true); // a refit would be dispatched at Loaded priority
        var zoomKept = Math.Abs(markup.Zoom - 0.8) < 0.001;

        // Crop to the middle and turn right; then show the crop tool mid-drag for the snapshot.
        markup.Tool = MarkupTool.Crop;
        markup.PointerDown(new(0.05, 0.05), false);
        markup.PointerMove(new(0.95, 0.95), false);
        markup.PointerUp();
        markup.Confirm();
        markup.RotateRightCommand.Execute(null);
        markup.Tool = MarkupTool.Blur;
        await SnapAsync(window, directory, "10b-Annotate-cropped").ConfigureAwait(true);

        await markup.SaveCopyCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SnapAsync(window, directory, "10c-Annotate-saved").ConfigureAwait(true);
        var document = markup.Document;
        // Away and back: the open picture and its marks must still be there.
        viewModel.CurrentPage = Page.Home;
        viewModel.CurrentPage = Page.Markup;
        var kept = ReferenceEquals(viewModel.Markup.Current, markup) && ReferenceEquals(markup.Document, document);
        await SnapAsync(window, directory, "10d-Annotate-returned").ConfigureAwait(true);
        viewModel.Markup.CloseCommand.Execute(null); // saved, so no question
        var closed = viewModel.Markup.Current is null;

        var saved = Directory.GetFiles(Path.GetDirectoryName(shot.FilePath)!, "* (annotated)*").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        string report;
        if (saved is null)
            report = "FAILED: no annotated copy. Message: " + markup.Message;
        else
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.UriSource = new Uri(saved);
            image.EndInit();
            var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
            int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
            var pixels = new byte[w * h * 4];
            bitmap.CopyPixels(pixels, w * 4, 0);
            (byte R, byte G, byte B) At(double fx, double fy)
            {
                var i = (Math.Clamp((int)(fy * h), 0, h - 1) * w + Math.Clamp((int)(fx * w), 0, w - 1)) * 4;
                return (pixels[i + 2], pixels[i + 1], pixels[i]);
            }
            var arrow = document.Marks.First(m => m.Tool == ClipForge.Core.Library.AnnotationTool.Arrow);
            var middle = At((arrow.Points[0].X + arrow.Points[^1].X) / 2, (arrow.Points[0].Y + arrow.Points[^1].Y) / 2);
            var blur = document.Marks.First(m => m.Tool == ClipForge.Core.Library.AnnotationTool.Blur);
            var (bl, bt, bw, bh) = blur.PixelBounds(w, h);
            // Within one block every pixel matches the block's top-left pixel.
            var x0 = (int)bl + blur.BlockSize; var y0 = (int)bt + blur.BlockSize;
            var blockUniform = Enumerable.Range(0, blur.BlockSize).All(dy => Enumerable.Range(0, blur.BlockSize)
                .All(dx => At((x0 + dx) / (double)w, (y0 + dy) / (double)h) == At(x0 / (double)w, y0 / (double)h)));
            var hashNow = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(shot.FilePath)));
            report = string.Join(Environment.NewLine,
                $"saved {Path.GetFileName(saved)} {w}x{h}; document {document.Width}x{document.Height}; match {(w, h) == (document.Width, document.Height)}",
                $"marks {document.Marks.Count}; rotation {document.Rotation}: " + string.Join(", ", document.Marks.Select(m => $"{m.Tool} {m.Color}")),
                $"arrow middle pixel {middle} (red expected)",
                $"blur block {blur.BlockSize}px uniform {blockUniform}",
                $"original unchanged {hashNow == originalHash}",
                $"message: {markup.Message}",
                $"kept after leaving the page {kept}; closed without asking {closed}",
                $"zoom kept after undoing a mark {zoomKept}");
        }
        await File.WriteAllTextAsync(Path.Combine(directory, "annotate-check.txt"), report).ConfigureAwait(true);
    }

    /// <summary>
    /// Runs every preview mode for a few seconds and writes down what arrived:
    /// size, real frame rate, and whether the picture has any content. The
    /// pixels are read from the graphics card, so this proves the whole path
    /// from the engine to this process.
    /// </summary>
    private static async Task CheckLivePreviewAsync(Window window, MainViewModel viewModel, string directory)
    {
        var results = new System.Collections.Generic.List<string>();
        var preview = viewModel.Preview;
        var original = preview.Mode;
        viewModel.CurrentPage = Page.Preview;
        foreach (var mode in Enum.GetValues<ClipForge.Core.Settings.PreviewMode>())
        {
            preview.Mode = mode;
            await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(true);
            if (preview.Surface is not { } surface)
            {
                results.Add($"{mode}: no live surface; page says \"{preview.RateText}\" \"{preview.Message}\"");
                continue;
            }
            var pixels = surface.ReadPixels() ?? [];
            var distinct = new System.Collections.Generic.HashSet<int>();
            for (var i = 0; i + 4 <= pixels.Length; i += 4 * 97)
                distinct.Add(BitConverter.ToInt32(pixels, i) & 0xFFFFFF);
            results.Add($"{mode}: {preview.RateText}; expected {surface.Info.Describe()}; {surface.FramesShown} shown; {distinct.Count} distinct colors");
        }
        preview.Mode = original;
        await SnapAsync(window, directory, "01-Preview-live").ConfigureAwait(true);
        await File.WriteAllTextAsync(Path.Combine(directory, "preview-check.txt"), string.Join(Environment.NewLine, results)).ConfigureAwait(true);
        await CheckInputOverlaysAsync(window, viewModel, directory).ConfigureAwait(true);
    }

    /// <summary>Gives the selected profile its own overlays, switches to it and back, and checks what the engine was told to use.</summary>
    private static async Task CheckProfileOverlaysAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var results = new System.Collections.Generic.List<string>();
        var overlays = viewModel.Preview.Overlays;
        var profiles = viewModel.Profiles;
        var id = profiles.Selected!.Profile.Id;
        string InUse() => string.Join(", ", services.Settings.Plugins.InputOverlays.Select(o => o.Preset)) is { Length: > 0 } list ? list : "none";
        string OfProfile() => services.Profiles.First(p => p.Id == id).Overrides.InputOverlays is { } list ? string.Join(", ", list.Select(o => o.Preset)) : "default";
        void Use(string preset) => overlays.PickCommand.Execute(overlays.Presets.First(p => p.Preset.Id == preset));
        var saved = TimeSpan.FromSeconds(1.5); // longer than the panel waits before it saves

        viewModel.CurrentPage = Page.Preview;
        overlays.StartAddingCommand.Execute(null);
        Use("bundled/wasd/wasd-full.json");
        // No wait: picking a profile right after a change must save that change to the defaults, not to the profile.
        profiles.SetUpInputOverlaysCommand.Execute(null);
        await Task.Delay(saved).ConfigureAwait(true);
        results.Add($"defaults: {InUse()}; profile: {OfProfile()}; editing it: {overlays.Target?.Label}; own list: {overlays.HasOwnList}; note: {overlays.TargetNote}");
        await SnapAsync(window, directory, "05c-Plugins-profile-default").ConfigureAwait(true);

        await overlays.SetModeAsync(ClipForge.Core.Settings.ProfileOverlays.Own).ConfigureAwait(true);
        results.Add($"own list starts as: {OfProfile()}");
        overlays.StartChangingCommand.Execute(null);
        Use("bundled/xbox-controller/xbox-controller.json");
        await Task.Delay(saved).ConfigureAwait(true);
        results.Add($"after changing it: profile {OfProfile()}; in use {InUse()}; note: {overlays.TargetNote}");
        await SnapAsync(window, directory, "05d-Plugins-profile-own").ConfigureAwait(true);

        viewModel.CurrentPage = Page.Profiles;
        profiles.Name += " 2"; // saving this page's own changes must keep the overlays
        await profiles.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        profiles.Name = "Apex Legends";
        await profiles.SaveCommand.ExecuteAsync(null).ConfigureAwait(true);
        results.Add($"after saving the profile: {OfProfile()}; row says: {profiles.InputOverlaysText}");
        await Task.Delay(TimeSpan.FromMilliseconds(500)).ConfigureAwait(true); // the page has to be laid out before it can scroll
        if (FindChildren<System.Windows.Controls.TextBlock>(window).FirstOrDefault(t => t.Text == "Plugins" && FindAncestor<Views.ProfilesView>(t) is not null) is { } title)
            title.BringIntoView(new Rect(0, 0, 10, 300));
        await SnapAsync(window, directory, "05e-Profiles-plugins").ConfigureAwait(true);

        await services.ActivateProfileAsync(services.Profiles.First(p => p.Id == id), "r5apex.exe").ConfigureAwait(true);
        viewModel.CurrentPage = Page.Preview;
        results.Add($"profile on: in use {InUse()}; page opens with {overlays.Target?.Label}");
        overlays.Edit("");
        results.Add($"defaults while the profile is on: {overlays.TargetNote}");
        await SnapAsync(window, directory, "05f-Plugins-defaults-not-in-use").ConfigureAwait(true);
        await services.ActivateProfileAsync(null).ConfigureAwait(true);
        results.Add($"profile off: in use {InUse()}");

        while (overlays.Items.Count > 0)
            overlays.RemoveCommand.Execute(overlays.Items[0]);
        await Task.Delay(saved).ConfigureAwait(true);
        results.Add($"defaults emptied: in use {InUse()}; profile still {OfProfile()}");
        await File.WriteAllTextAsync(Path.Combine(directory, "profile-overlays-check.txt"), string.Join(Environment.NewLine, results)).ConfigureAwait(true);
    }

    /// <summary>
    /// Adds, changes and removes input overlays the way the Plugins panel does. Sends no key presses, and "Always"
    /// is on for a moment only, so nothing typed on this PC ends up in a picture.
    /// </summary>
    private static async Task CheckInputOverlaysAsync(Window window, MainViewModel viewModel, string directory)
    {
        if (Application.Current is not App { Services: { } services })
            return;
        var results = new System.Collections.Generic.List<string>();
        var overlays = viewModel.Preview.Overlays;
        await SnapAsync(window, directory, "01a-Plugins-empty").ConfigureAwait(true);

        overlays.StartAddingCommand.Execute(null);
        await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(true); // the pictures load in the background
        results.Add($"presets listed: {overlays.Presets.Count}, without a picture: {overlays.Presets.Count(p => p.Picture is null)}");
        await SnapAsync(window, directory, "01b-Plugins-presets").ConfigureAwait(true);
        overlays.Kind = OverlayKind.Controller;
        overlays.Search = "xbox";
        results.Add("controller presets with \"xbox\": " + string.Join(", ", overlays.Presets.Select(p => p.Name)));
        await SnapAsync(window, directory, "01c-Plugins-search").ConfigureAwait(true);
        overlays.Kind = OverlayKind.All;
        overlays.Search = "";

        void Use(string id) => overlays.PickCommand.Execute(overlays.Presets.First(p => p.Preset.Id == id));
        Use("bundled/wasd/wasd-full.json");
        await SnapAsync(window, directory, "01d-Plugins-keyboard").ConfigureAwait(true);
        overlays.StartAddingCommand.Execute(null);
        Use("bundled/inphic/IN10.json");
        var mouse = overlays.Selected!;
        mouse.Image = mouse.Images[^1];
        var chosenLook = mouse.Settings.Image;
        overlays.Selected = overlays.Items[0];
        overlays.Selected = mouse;
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        results.Add($"the look survives switching overlays: {mouse.Settings.Image == chosenLook}");
        overlays.StartAddingCommand.Execute(null);
        Use("bundled/xbox-controller/xbox-controller.json");
        overlays.Selected!.OpacityPercent = 60;
        overlays.SnapCommand.Execute("1,1");
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        results.Add($"saved: {services.GlobalSettings.Plugins.InputOverlays.Count} overlays; problems: {string.Join("|", overlays.Items.Select(i => i.Problem))}");
        await SnapAsync(window, directory, "01e-Plugins-three-overlays").ConfigureAwait(true);

        // Drawn by the engine instead of as a stand-in. The box has to fit what it draws.
        overlays.Selected.OpacityPercent = 100;
        overlays.Selected.Show = ClipForge.Core.Settings.InputOverlayShow.Always;
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(true);
        results.Add($"live after choosing Always: {overlays.Selected.IsLive}");
        await SnapAsync(window, directory, "01f-Plugins-always").ConfigureAwait(true);
        overlays.Selected = overlays.Items[0];
        overlays.Selected.Show = ClipForge.Core.Settings.InputOverlayShow.Always;
        window.UpdateLayout();
        foreach (var scroller in FindChildren<System.Windows.Controls.ScrollViewer>(FindChild<Views.PreviewView>(window)!))
            scroller.ScrollToEnd();
        await SnapAsync(window, directory, "01g-Plugins-bottom").ConfigureAwait(true);

        while (overlays.Items.Count > 0)
            overlays.RemoveCommand.Execute(overlays.Items[0]);
        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(true);
        results.Add($"after removing all: {services.GlobalSettings.Plugins.InputOverlays.Count} saved");
        await File.WriteAllTextAsync(Path.Combine(directory, "plugins-check.txt"), string.Join(Environment.NewLine, results)).ConfigureAwait(true);
    }

    private static async Task SnapAsync(Window window, string directory, string name)
    {
        await Task.Delay(SettleDelay).ConfigureAwait(true);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        Save(window, Path.Combine(directory, name + ".png"));
    }

    private static void Save(Window window, string path)
    {
        // Render the window's content root at the monitor's DPI so text looks as it does on screen.
        if (window.Content is FrameworkElement root)
            SaveElement(root, window.Background, path);
    }

    private static void SaveElement(FrameworkElement root, Brush? backdrop, string path)
    {
        if (root.ActualWidth <= 0)
            return;
        var dpi = VisualTreeHelper.GetDpi(root);
        var bitmap = new RenderTargetBitmap(
            (int)Math.Ceiling(root.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(root.ActualHeight * dpi.DpiScaleY),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);

        // RenderTargetBitmap ignores the window background, so paint it first;
        // otherwise transparent areas come out black or checkered in viewers.
        // The root is then rendered directly, NOT through a VisualBrush: a
        // brush scales the visual's full bounds (including any overflow) into
        // the rectangle, which would hide layout overflow instead of showing it.
        var background = new DrawingVisual();
        using (var context = background.RenderOpen())
            context.DrawRectangle(backdrop ?? Brushes.Black, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
        bitmap.Render(background);
        bitmap.Render(root);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
