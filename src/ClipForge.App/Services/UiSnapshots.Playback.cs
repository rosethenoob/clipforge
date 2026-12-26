using System.Collections.Generic;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using ClipForge.App.ViewModels;
using ClipForge.App.Views;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;

namespace ClipForge.App.Services;

/// <summary>
/// Flyleaf in the Library and Sessions, and what replaces it when it can't be used: AV1's question, progress, stopping, and
/// that the converted copy really opens. Generated, silent clips.
/// </summary>
internal static partial class UiSnapshots
{
    private static async Task PlayAv1Async(SceneContext scene)
    {
        Playback.FlyleafEngine.IsAllowed = false; // it plays AV1 without any of this
        try
        {
            await PlayConvertedAsync(scene).ConfigureAwait(true);
        }
        finally
        {
            Playback.FlyleafEngine.IsAllowed = true;
        }
    }

    private static async Task PlayFlyleafAsync(SceneContext scene)
    {
        var services = scene.Services;
        var library = scene.ViewModel.Library;
        var folder = Directory.CreateDirectory(Path.Combine(services.LibraryRoot, "Halo Infinite", "2026-12-12")).FullName;
        var av1 = Path.Combine(folder, "Halo Infinite 2026-12-12 20-00-00.mp4");
        var longClip = Path.Combine(folder, "Halo Infinite 2026-12-12 20-10-00.mp4");
        var damaged = Path.Combine(folder, "Halo Infinite 2026-12-12 20-20-00.mp4");
        await Task.WhenAll(MakeAv1Async(services, av1, "2560x1440", 60, 12), MakeAv1Async(services, longClip, "640x360", 30, 310), MakeAv1Async(services, damaged, "320x180", 30, 5)).ConfigureAwait(true);
        scene.ViewModel.CurrentPage = Page.Clips;
        await Task.Run(() => services.Library.ScanAsync(services.LibraryRoot)).ConfigureAwait(true);
        await library.RefreshAsync().ConfigureAwait(true);
        await File.WriteAllBytesAsync(damaged, new byte[200_000]).ConfigureAwait(true); // after the scan, or the Library wouldn't list it
        await SceneContext.UntilAsync(() => FindChild<LibraryView>(scene.Window) is not null).ConfigureAwait(true);
        var view = FindChild<LibraryView>(scene.Window)!;
        var player = view.Player;
        var cache = Path.Combine(services.Paths.DataRoot, "cache", "playable");
        void Select(string path) => view.Items.SelectedItem = library.Items.First(i => i.Record.FilePath == path);
        bool Open() => player.Seek.IsEnabled;
        bool ByFlyleaf() => player.Playback is Playback.FlyleafPlayback;

        var watch = Stopwatch.StartNew();
        Select(av1);
        scene.Check("AV1 opens", await SceneContext.UntilAsync(Open).ConfigureAwait(true));
        scene.Check($"with Flyleaf, from the original, in {watch.ElapsedMilliseconds} ms", ByFlyleaf() && player.Source == av1 && Converted(cache) == 0);
        scene.Check($"its length is right ({player.Seek.Maximum:0.00} s)", Math.Abs(player.Seek.Maximum - 12) < 0.1);
        await scene.SnapAsync("51a-Flyleaf-open").ConfigureAwait(true);
        scene.Check($"the first picture is there ({PictureColors(player, Path.Combine(scene.Directory, "51a-Flyleaf-picture.png"))} colors)", PictureColors(player) >= 6);

        // The picture is a window of its own: input there has to reach the page.
        var picture = ((FlyleafLib.Controls.WPF.FlyleafHost)player.Playback!.View).Surface;
        view.Items.Focus();
        var focused = System.Windows.Input.Keyboard.FocusedElement;
        picture.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
        await Task.Delay(400).ConfigureAwait(true);
        scene.Check($"a click on the picture plays ({player.CurrentSeconds:0.0} s)", player.CurrentSeconds > 0.1);
        player.Pause();
        scene.Check("and the keyboard stays with the page", System.Windows.Input.Keyboard.FocusedElement == focused);
        // The same with a click as Windows sends it, which can also move the focus between windows.
        var handle = new System.Windows.Interop.WindowInteropHelper(picture).Handle;
        const uint mouseActivate = 0x21, mouseMove = 0x200, buttonDown = 0x201, buttonUp = 0x202;
        var before = player.CurrentSeconds;
        PlaybackNative.SendMessage(handle, mouseActivate, new System.Windows.Interop.WindowInteropHelper(scene.Window).Handle, 1 | (nint)(buttonDown << 16));
        PlaybackNative.SendMessage(handle, mouseMove, 0, 40 | 40 << 16); // a real click always has one before it, and WPF may drop a press without it
        PlaybackNative.SendMessage(handle, buttonDown, 1, 40 | 40 << 16);
        PlaybackNative.SendMessage(handle, buttonUp, 0, 40 | 40 << 16);
        await Task.Delay(400).ConfigureAwait(true);
        // WPF drops these messages, for every window of ClipForge, while another program is in front. Don't take the focus from the user for it.
        if (PlaybackNative.GetForegroundWindow() == new System.Windows.Interop.WindowInteropHelper(scene.Window).Handle)
            scene.Check($"a click from Windows does the same ({player.CurrentSeconds - before:0.0} s further)", player.CurrentSeconds > before + 0.1);
        else
            scene.Report.Add("skipped a click from Windows: another program is in front");
        player.Pause();
        scene.Check("and leaves the keyboard focus alone", System.Windows.Input.Keyboard.FocusedElement == focused);
        var pane = FindParent<System.Windows.Controls.ScrollViewer>(player)!;
        picture.RaiseEvent(new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, -120) { RoutedEvent = UIElement.PreviewMouseWheelEvent });
        await Task.Delay(300).ConfigureAwait(true);
        scene.Check($"the wheel over it scrolls the page ({pane.VerticalOffset:0})", pane.VerticalOffset > 0);
        pane.ScrollToTop();
        player.SeekTo(5);
        await Task.Delay(700).ConfigureAwait(true);
        scene.Check($"it seeks ({player.CurrentSeconds:0.000} s)", Math.Abs(player.CurrentSeconds - 5) < 0.02);
        player.HandleKey(System.Windows.Input.Key.Right);
        await Task.Delay(300).ConfigureAwait(true);
        scene.Check($"one frame forward ({player.CurrentSeconds:0.000} s)", Math.Abs(player.CurrentSeconds - 5 - 1 / 60.0) < 0.005);
        player.HandleKey(System.Windows.Input.Key.Left);
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check($"and back ({player.CurrentSeconds:0.000} s)", Math.Abs(player.CurrentSeconds - 5) < 0.005);
        player.Play();
        await Task.Delay(1500).ConfigureAwait(true);
        player.Pause();
        scene.Check($"it plays (at {player.CurrentSeconds:0.0} s)", player.CurrentSeconds is > 6 and < 7);
        player.SeekTo(11.5, play: true);
        scene.Check("at the end it goes back to the start", await SceneContext.UntilAsync(() => player.CurrentSeconds < 0.05 && (string)player.PlayButton.Content == "\uE768").ConfigureAwait(true));
        player.Play();
        await Task.Delay(700).ConfigureAwait(true);
        scene.Check($"and plays again ({player.CurrentSeconds:0.0} s)", player.CurrentSeconds > 0.3);

        // How long it takes to get going, again and again: after a pause, and after the end.
        async Task<double> StartAsync()
        {
            var from = player.CurrentSeconds;
            var watch = Stopwatch.StartNew();
            player.Play();
            while (player.CurrentSeconds <= from + 0.03 && watch.ElapsedMilliseconds < 3000)
                await Task.Delay(10).ConfigureAwait(true);
            return watch.ElapsedMilliseconds;
        }
        var resumes = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            player.Pause();
            await Task.Delay(150).ConfigureAwait(true);
            resumes.Add(await StartAsync().ConfigureAwait(true));
        }
        scene.Check($"it goes on after a pause within {resumes.Max():0} ms ({string.Join(" ", resumes)})", resumes.Max() < 500);
        var restarts = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            player.SeekTo(11.7, play: true);
            await SceneContext.UntilAsync(() => player.CurrentSeconds < 0.05 && (string)player.PlayButton.Content == "\uE768").ConfigureAwait(true);
            restarts.Add(await StartAsync().ConfigureAwait(true));
        }
        scene.Check($"and after the end within {restarts.Max():0} ms ({string.Join(" ", restarts)})", restarts.Max() < 700);
        player.Pause();

        // Full screen and back, both ways out.
        foreach (var way in new[] { "button", "closed" })
        {
            player.SeekTo(3);
            player.HandleKey(System.Windows.Input.Key.F);
            await Task.Delay(700).ConfigureAwait(true);
            var full = Window.GetWindow(player.Playback!.View)!; // not by title: Flyleaf's picture window has the same one
            scene.Check($"full screen ({way}): the picture moved along", full != scene.Window && player.Playback!.View.ActualWidth > 1000 && PictureColors(player) >= 6);
            if (way == "button")
                player.HandleKey(System.Windows.Input.Key.F);
            else
                full.Close();
            await Task.Delay(700).ConfigureAwait(true);
            var surface = ((FlyleafLib.Controls.WPF.FlyleafHost)player.Playback!.View).Surface;
            scene.Check($"and back ({way})", Window.GetWindow(player.Playback.View) == scene.Window && surface is { IsVisible: true } && Open() && PictureColors(player) >= 6);
            player.SeekTo(4);
            await Task.Delay(500).ConfigureAwait(true);
            await scene.SnapAsync($"51b-Flyleaf-after-full-screen-{way}").ConfigureAwait(true);
        }

        // The file isn't locked while it's shown.
        var moved = av1 + ".renamed";
        File.Move(av1, moved);
        player.SeekTo(8);
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check("the clip can be renamed while it's open, and still plays", File.Exists(moved) && Math.Abs(player.CurrentSeconds - 8) < 0.02);
        File.Move(moved, av1);

        // Files Flyleaf can't open go to Windows' player, and then on to the usual message.
        Select(damaged);
        var gaveUp = await SceneContext.UntilAsync(() => player.Loader!.Step == PlaybackStep.Failed).ConfigureAwait(true);
        scene.Check("a damaged clip ends in a message: " + player.MessageText.Text, gaveUp && !Open());
        await scene.SnapAsync("51c-Flyleaf-damaged").ConfigureAwait(true);
        Select(av1);
        scene.Check("the next clip opens with Flyleaf again", await SceneContext.UntilAsync(() => Open() && ByFlyleaf()).ConfigureAwait(true));

        // Several sound tracks: no copy needed anymore.
        var tracks = library.Items.FirstOrDefault(i => i.IsVideo && i.Record.AudioTracks > 1);
        if (tracks is not null)
        {
            view.Items.SelectedItem = tracks;
            scene.Check("a clip with several sound tracks plays from the original", await SceneContext.UntilAsync(() => Open() && player.Source == tracks.Record.FilePath && ByFlyleaf()).ConfigureAwait(true));
        }

        // Quick changes, as when holding the down arrow in the list.
        var videos = library.Items.Where(i => i.IsVideo && i.Record.FilePath != damaged).ToList();
        for (var i = 0; i < 30; i++)
        {
            view.Items.SelectedItem = videos[i % videos.Count];
            await Task.Delay(i % 3 * 25).ConfigureAwait(true);
        }
        Select(av1);
        scene.Check("after 30 quick changes the last clip is the one shown", await SceneContext.UntilAsync(() => Open() && player.Source == av1 && Math.Abs(player.Seek.Maximum - 12) < 0.1).ConfigureAwait(true));

        // Another page: the picture must not stay on top of it.
        var hidden = ((FlyleafLib.Controls.WPF.FlyleafHost)player.Playback!.View).Surface;
        scene.ViewModel.CurrentPage = Page.Settings;
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check("leaving the page lets go of the video", player.Playback is null && hidden is not { IsVisible: true });
        await scene.SnapAsync("51d-Flyleaf-other-page").ConfigureAwait(true);

        // Sessions: the whole long AV1 recording, and one bookmark in it. Neither is converted or asked about.
        var started = DateTime.UtcNow.AddMinutes(-10);
        services.Sessions.Start(new SessionRecord("flyleaf-session", longClip, "Halo Infinite", started, null, SessionStatus.Recording));
        services.Sessions.AddBookmark(new BookmarkRecord("flyleaf-bookmark", "flyleaf-session", 120, started.AddSeconds(120), "Triple kill", ""));
        services.Sessions.Finish("flyleaf-session", started.AddSeconds(310), SessionStatus.Completed);
        var sessions = scene.ViewModel.Sessions;
        scene.ViewModel.CurrentPage = Page.Sessions;
        services.NotifyLibraryChanged();
        await SceneContext.UntilAsync(() => sessions.Sessions.Any(s => s.Session.Id == "flyleaf-session")).ConfigureAwait(true);
        sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "flyleaf-session");
        await sessions.WatchRecordingCommand.ExecuteAsync(null).ConfigureAwait(true);
        await SceneContext.UntilAsync(() => FindChild<ClipPlayer>(scene.Window) is { } p && p.Seek.IsEnabled).ConfigureAwait(true);
        var sessionPlayer = FindChild<ClipPlayer>(scene.Window)!;
        scene.Check($"the whole AV1 recording plays at once ({sessionPlayer.Seek.Maximum:0} s)", sessionPlayer.Playback is Playback.FlyleafPlayback && sessionPlayer.Seek.Maximum > 300);
        await Task.Delay(1000).ConfigureAwait(true);
        scene.Check($"by itself (at {sessionPlayer.CurrentSeconds:0.0} s)", sessionPlayer.CurrentSeconds > 0.4);
        await scene.SnapAsync("51e-Flyleaf-session").ConfigureAwait(true);
        await sessions.PreviewCommand.ExecuteAsync(sessions.Bookmarks.Single()).ConfigureAwait(true);
        scene.Check("a bookmark plays", await SceneContext.UntilAsync(() => sessionPlayer.Seek.IsEnabled && sessionPlayer.Seek.Maximum is > 1 and < 120).ConfigureAwait(true));
        scene.Check("and nothing was converted", Converted(cache) == 0 && sessionPlayer.Playback is Playback.FlyleafPlayback);
        sessions.StopPreview();
    }

    private static async Task PlayConvertedAsync(SceneContext scene)
    {
        var services = scene.Services;
        var library = scene.ViewModel.Library;
        var folder = Directory.CreateDirectory(Path.Combine(services.LibraryRoot, "Halo Infinite", "2026-12-11")).FullName;
        var clip = Path.Combine(folder, "Halo Infinite 2026-12-11 20-00-00.mp4");
        var other = Path.Combine(folder, "Halo Infinite 2026-12-11 20-05-00.mp4");
        var longClip = Path.Combine(folder, "Halo Infinite 2026-12-11 20-10-00.mp4");
        await Task.WhenAll(MakeAv1Async(services, clip, "2560x1440", 60, 60), MakeAv1Async(services, other, "1920x1080", 60, 60), MakeAv1Async(services, longClip, "320x180", 10, 310)).ConfigureAwait(true);
        var before = SHA256.HashData(await File.ReadAllBytesAsync(clip).ConfigureAwait(true));

        scene.ViewModel.CurrentPage = Page.Clips;
        await Task.Run(() => services.Library.ScanAsync(services.LibraryRoot)).ConfigureAwait(true);
        await library.RefreshAsync().ConfigureAwait(true);
        await SceneContext.UntilAsync(() => FindChild<LibraryView>(scene.Window) is not null).ConfigureAwait(true);
        var view = FindChild<LibraryView>(scene.Window)!;
        var player = view.Player;
        void Select(string path) => view.Items.SelectedItem = library.Items.First(i => i.Record.FilePath == path);

        // Library: converts by itself, shows it, and the window keeps answering.
        var slowest = TimeSpan.Zero;
        var since = Stopwatch.StartNew();
        var beat = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(15) };
        beat.Tick += (_, _) =>
        {
            slowest = since.Elapsed > slowest ? since.Elapsed : slowest;
            since.Restart();
        };
        Select(clip);
        scene.Check("the scan knows it's AV1", library.Selected?.Record.VideoCodec == "av1");
        await SceneContext.UntilAsync(() => player.Loader?.Progress > 0.05).ConfigureAwait(true);
        since.Restart();
        beat.Start();
        scene.Check($"it says so: {player.MessageText.Text}", player.MessageText.Text.StartsWith("Converting", StringComparison.Ordinal) && player.ConvertBar.IsVisible && player.ConvertButton.IsVisible);
        await Task.Delay(1000).ConfigureAwait(true);
        beat.Stop();
        scene.Check($"the window kept answering (longest pause {slowest.TotalMilliseconds:0} ms)", slowest < TimeSpan.FromMilliseconds(200));
        await scene.SnapAsync("50a-Av1-converting").ConfigureAwait(true);

        // Stop, then pick it up again.
        player.ConvertButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        scene.Check("Stop offers Convert again: " + player.MessageText.Text, player.Loader!.Step == PlaybackStep.Asking && !player.ConvertBar.IsVisible);
        var cache = Path.Combine(services.Paths.DataRoot, "cache", "playable");
        scene.Check("and leaves no file", await SceneContext.UntilAsync(() => Converted(cache) == 0 && Unfinished(cache) == 0).ConfigureAwait(true));
        await scene.SnapAsync("50b-Av1-stopped").ConfigureAwait(true);
        player.ConvertButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        scene.Check("the converted copy opens in the player", await SceneContext.UntilAsync(() => player.Seek.Maximum > 59).ConfigureAwait(true));
        scene.Check("the message is gone", player.MessageText.Text.Length == 0 && !player.ConvertBar.IsVisible && !player.ConvertButton.IsVisible);
        player.Play();
        await Task.Delay(1500).ConfigureAwait(true);
        player.Pause();
        scene.Check($"and plays (at {player.CurrentSeconds:0.0} s)", player.CurrentSeconds > 0.5);
        await scene.SnapAsync("50c-Av1-playing").ConfigureAwait(true);
        var after = SHA256.HashData(await File.ReadAllBytesAsync(clip).ConfigureAwait(true));
        scene.Check("the original is unchanged", before.SequenceEqual(after));
        scene.Check("sharing hands over the original", await services.ShareCopies.GetAsync(clip, 1).ConfigureAwait(true) == clip);

        // Leaving a clip ends its conversion.
        Select(other);
        await SceneContext.UntilAsync(() => Unfinished(cache) > 0).ConfigureAwait(true);
        Select(longClip);
        scene.Check("another clip ends the conversion", await SceneContext.UntilAsync(() => Unfinished(cache) == 0).ConfigureAwait(true) && Converted(cache) == 1);
        scene.Check("a long clip asks first: " + player.MessageText.Text, player.Loader.Step == PlaybackStep.Asking && (string)player.ConvertButton.Content == "Convert");
        await scene.SnapAsync("50d-Av1-long-asks").ConfigureAwait(true);

        // H.264 is untouched by all this.
        view.Items.SelectedItem = library.Items.First(i => i.IsVideo && i.Record.VideoCodec == "h264");
        scene.Check("H.264 opens without converting", await SceneContext.UntilAsync(() => player.Seek.IsEnabled && player.Seek.Maximum > 1).ConfigureAwait(true) && Converted(cache) == 1 && !player.ConvertButton.IsVisible);

        // Editor: the finished copy is used at once, and a new clip shows its progress over the frame.
        var editor = scene.ViewModel.Editor;
        editor.Load(library.Items.First(i => i.Record.FilePath == clip).Record);
        scene.ViewModel.CurrentPage = Page.Editor;
        await SceneContext.UntilAsync(() => FindChild<EditorView>(scene.Window) is not null).ConfigureAwait(true);
        var editorView = FindChild<EditorView>(scene.Window)!;
        scene.Check("the Editor opens the copy", await SceneContext.UntilAsync(() => editorView.Player.NaturalVideoWidth == 2560).ConfigureAwait(true) && !editorView.ConvertPanel.IsVisible);
        editor.CloseProjectCommand.Execute(null);
        editor.Load(library.Items.First(i => i.Record.FilePath == other).Record);
        scene.Check("the Editor shows a conversion", await SceneContext.UntilAsync(() => editorView.ConvertPanel.IsVisible).ConfigureAwait(true));
        await scene.SnapAsync("50e-Av1-editor-converting").ConfigureAwait(true);
        scene.Check("and opens it when it's done", await SceneContext.UntilAsync(() => editorView.Player.NaturalVideoWidth == 1920 && !editorView.ConvertPanel.IsVisible).ConfigureAwait(true));
        editor.CloseProjectCommand.Execute(null);
        editor.Load(library.Items.First(i => i.Record.FilePath == longClip).Record);
        await Task.Delay(500).ConfigureAwait(true);
        scene.Check("the Editor asks about a long one: " + editorView.ConvertText.Text, editorView.ConvertPanel.IsVisible && (string)editorView.ConvertButton.Content == "Convert");
        await scene.SnapAsync("50f-Av1-editor-asks").ConfigureAwait(true);
        editor.CloseProjectCommand.Execute(null);

        // Sessions: a long recording asks, a bookmark in it only converts its own part.
        var started = DateTime.UtcNow.AddMinutes(-10);
        services.Sessions.Start(new SessionRecord("av1-session", longClip, "Halo Infinite", started, null, SessionStatus.Recording));
        services.Sessions.AddBookmark(new BookmarkRecord("av1-bookmark", "av1-session", 120, started.AddSeconds(120), "Triple kill", ""));
        services.Sessions.Finish("av1-session", started.AddSeconds(310), SessionStatus.Completed);
        var sessions = scene.ViewModel.Sessions;
        scene.ViewModel.CurrentPage = Page.Sessions;
        services.NotifyLibraryChanged();
        await SceneContext.UntilAsync(() => sessions.Sessions.Any(s => s.Session.Id == "av1-session")).ConfigureAwait(true);
        sessions.Selected = sessions.Sessions.First(s => s.Session.Id == "av1-session");
        await sessions.WatchRecordingCommand.ExecuteAsync(null).ConfigureAwait(true);
        scene.Check("a long recording asks first: " + sessions.PreviewStatus, sessions.PreviewLoader.Step == PlaybackStep.Asking);
        await scene.SnapAsync("50g-Av1-session-asks").ConfigureAwait(true);
        await sessions.PreviewCommand.ExecuteAsync(sessions.Bookmarks.Single()).ConfigureAwait(true);
        var sessionPlayer = FindChild<ClipPlayer>(scene.Window)!;
        scene.Check("a bookmark in it plays without asking", await SceneContext.UntilAsync(() => sessionPlayer.Seek.Maximum is > 1 and < 120).ConfigureAwait(true));
        sessions.StopPreview();
        scene.Check("no unfinished files at the end", Unfinished(cache) == 0);
    }

    /// <summary>
    /// How many different colors Flyleaf's picture has (the test picture has bars), and a file of it. Only that window is
    /// read, never the screen: the pictures of the page can't show it.
    /// </summary>
    private static int PictureColors(ClipPlayer player, string? saveAs = null)
    {
        if (player.Playback?.View is not FlyleafLib.Controls.WPF.FlyleafHost { SurfaceHandle: var window } host || window == IntPtr.Zero)
            return 0;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(host);
        using var bitmap = new System.Drawing.Bitmap(Math.Max(1, (int)(host.ActualWidth * dpi.DpiScaleX)), Math.Max(1, (int)(host.ActualHeight * dpi.DpiScaleY)));
        using (var graphics = System.Drawing.Graphics.FromImage(bitmap))
        {
            var target = graphics.GetHdc();
            const uint renderFullContent = 2; // without it, Direct3D windows come out black
            PlaybackNative.PrintWindow(window, target, renderFullContent);
            graphics.ReleaseHdc(target);
        }
        if (saveAs is not null)
            bitmap.Save(saveAs, System.Drawing.Imaging.ImageFormat.Png);
        var colors = new System.Collections.Generic.HashSet<int>();
        for (var x = 0; x < 64; x++)
        {
            var pixel = bitmap.GetPixel(x * bitmap.Width / 64, bitmap.Height * 2 / 3);
            colors.Add((pixel.R / 64 << 8) | (pixel.G / 64 << 4) | (pixel.B / 64));
        }
        return colors.Count;
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        for (var parent = System.Windows.Media.VisualTreeHelper.GetParent(child); parent is not null; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
        {
            if (parent is T found)
                return found;
        }
        return null;
    }

    private static class PlaybackNative
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern IntPtr GetForegroundWindow();

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern bool PrintWindow(IntPtr window, IntPtr target, uint flags);

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
        [System.Runtime.InteropServices.DefaultDllImportSearchPaths(System.Runtime.InteropServices.DllImportSearchPath.System32)]
        internal static extern IntPtr SendMessage(IntPtr window, uint message, nint wParam, nint lParam);
    }

    private static int Unfinished(string cache) => Directory.Exists(cache) ? Directory.GetFiles(cache, "*.partial.mp4").Length : 0;

    private static int Converted(string cache) =>
        Directory.Exists(cache) ? Directory.GetFiles(cache, "*_h264.mp4").Length : 0;

    private static async Task MakeAv1Async(AppServices services, string path, string size, int fps, int seconds)
    {
        var (exitCode, errors) = await services.Media!.RunFfmpegAsync(
        [
            "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate={fps}:duration={seconds}", "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
            "-shortest", "-pix_fmt", "yuv420p", "-c:v", "libsvtav1", "-preset", "12", "-g", $"{fps}", "-c:a", "aac", path,
        ], CancellationToken.None).ConfigureAwait(false);
        if (exitCode != 0)
            throw new InvalidOperationException(errors);
    }
}
