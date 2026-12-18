using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClipForge.Core.Capture;
using ClipForge.Core.Engine;
using ClipForge.Core.Settings;

namespace ClipForge.App.Services;

/// <summary>A capture problem the user can act on: which game, and what's wrong.</summary>
public sealed record CaptureNotice(string Executable, string Game, string Message);

/// <summary>
/// Watches game capture for the two ways it fails quietly, so the user finds out before saving a clip that matters:
/// </summary>
/// <remarks>
/// BLOCKED: a fullscreen game has been in front for a while and the hook never attached (anti-cheat, mostly). With
/// the monitor fallback on, clips still show the monitor, but nobody chose that.
///
/// FIRST CHECK: the first time the hook attaches to a game, three frames a couple of seconds apart are taken to a
/// temporary folder, sampled small and deleted at once. All black or not moving means the hook attached but sees
/// nothing. The result is remembered per executable, so each game is checked once.
///
/// Both only run with game capture on "any fullscreen game": with a chosen game, another game in front is expected
/// not to be captured. Runs on a 2-second dispatcher timer, like ProfileSwitcher.
/// </remarks>
public sealed class CaptureWatcher : IDisposable
{
    /// <summary>Long enough for a game to finish loading after the hook attaches; loading screens are often black.</summary>
    private static readonly TimeSpan CheckAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameGap = TimeSpan.FromSeconds(2);
    private const int CheckFrames = 3;

    private readonly AppServices _services;
    private readonly CaptureCheckStore _store;
    private readonly BlockedCaptureTracker _blocked = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private string? _hookedExecutable;
    private DateTime _hookedSinceUtc;
    private bool _checking;

    /// <summary>Raised on the UI thread when there's something to warn about; null clears the warning.</summary>
    public event Action<CaptureNotice?>? NoticeChanged;

    public CaptureNotice? Notice { get; private set; }

    public CaptureWatcher(AppServices services)
    {
        _services = services;
        _store = new CaptureCheckStore(Path.Combine(services.Paths.DataRoot, "capture-checks.json"));
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
        services.SettingsChanged += OnSettingsChanged;
    }

    /// <summary>Switches to recording the whole monitor, for every game. The user asked for it with one click.</summary>
    public async Task RecordWholeMonitorAsync()
    {
        var global = _services.GlobalSettings;
        await _services.UpdateSettingsAsync(global with { Capture = global.Capture with { Source = CaptureSource.Monitor } });
        SetNotice(null);
    }

    /// <summary>Hides the warning and never shows it for this game again.</summary>
    public void Quiet()
    {
        if (Notice is { } notice)
            _store.Quiet(notice.Executable);
        SetNotice(null);
    }

    private void OnSettingsChanged()
    {
        // Leaving game capture answers the warning.
        if (_services.GlobalSettings.Capture.Source != CaptureSource.Game)
            ViewModels.Formatting.OnUi(() => SetNotice(null));
    }

    private void Tick()
    {
        var capture = _services.Settings.Capture;
        if (capture.Source != CaptureSource.Game || capture.WindowSpec.Length > 0 || _services.Engine.State != EngineState.Ready)
            return;

        var target = _services.Engine.CaptureTarget;
        var hooked = target is { Kind: "game", Executable.Length: > 0 };
        var foreground = GameDetector.DetectForeground();
        var game = foreground is { IsFullscreen: true } && !GameDetector.IsKnownNonGame(foreground.Executable) ? foreground : null;

        if (_blocked.Update(DateTime.UtcNow, game?.Executable, hooked) is { } blocked && !_store.IsQuiet(blocked))
        {
            var name = game!.Name;
            SetNotice(new CaptureNotice(blocked, name, capture.FallbackToMonitor
                ? $"Game capture can't attach to {name}, often because of its anti-cheat, so your clips show the whole monitor instead."
                : $"Game capture can't attach to {name}, often because of its anti-cheat, so your clips have no picture."));
        }
        else if (hooked && Notice is { } shown && string.Equals(shown.Executable, target!.Executable, StringComparison.OrdinalIgnoreCase) && _store.ResultFor(shown.Executable) is null)
        {
            SetNotice(null); // the blocked game was hooked after all
        }

        if (!hooked)
        {
            _hookedExecutable = null;
            return;
        }
        if (!string.Equals(_hookedExecutable, target!.Executable, StringComparison.OrdinalIgnoreCase))
        {
            _hookedExecutable = target.Executable;
            _hookedSinceUtc = DateTime.UtcNow;
        }
        if (!_checking && DateTime.UtcNow - _hookedSinceUtc >= CheckAfter && !_store.WasChecked(target.Executable))
            _ = CheckAsync(target.Executable, GameDetector.NameFromExecutable(target.Executable));
    }

    private async Task CheckAsync(string executable, string game)
    {
        _checking = true;
        var folder = Path.Combine(Path.GetTempPath(), "ClipForge", "capture-check");
        try
        {
            Directory.CreateDirectory(folder);
            var frames = new List<byte[]>();
            for (var i = 0; i < CheckFrames; i++)
            {
                if (i > 0)
                    await Task.Delay(FrameGap);
                // The hook can let go mid-check (the game closed or lost focus): then the frames aren't the game's.
                if (_services.Engine.CaptureTarget is not { Kind: "game" } target ||
                    !string.Equals(target.Executable, executable, StringComparison.OrdinalIgnoreCase))
                    return;
                var path = Path.Combine(folder, $"frame{i}.png");
                await _services.Engine.SendAsync("screenshot", new JsonObject { ["path"] = path, ["format"] = "png", ["quality"] = 90 });
                frames.Add(Sample(path));
                File.Delete(path); // the user's game picture doesn't stay on disk
            }
            var result = CaptureCheck.Judge(frames, _services.Silence.GameSilent);
            _store.Remember(executable, result);
            _services.Clips.LogActivity("capture", result.Passed
                ? $"Checked game capture for {game}: the picture is fine."
                : $"Checked game capture for {game}: {(result.Black ? "black" : "not moving")}.");
            if (!result.Passed && !_store.IsQuiet(executable))
                SetNotice(new CaptureNotice(executable, game, result.Describe(game)));
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            // Not judged; tried again the next time the game is hooked.
            _services.Clips.LogActivity("capture", $"Couldn't check game capture for {game}: {ex.Message}");
        }
        finally
        {
            _checking = false;
            TryDelete(folder);
        }
    }

    /// <summary>The picture shrunk to a small gray grid; that's all the check needs.</summary>
    internal static byte[] Sample(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // read now, so the file can be deleted
        image.UriSource = new Uri(path);
        image.DecodePixelWidth = CaptureCheck.SampleWidth;
        image.EndInit();
        var scaled = new TransformedBitmap(image, new ScaleTransform(1, (double)CaptureCheck.SampleHeight / image.PixelHeight));
        var gray = new FormatConvertedBitmap(scaled, PixelFormats.Gray8, null, 0);
        var luma = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(luma, gray.PixelWidth, 0);
        return luma;
    }

    private static void TryDelete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void SetNotice(CaptureNotice? notice)
    {
        if (notice == Notice)
            return;
        Notice = notice;
        NoticeChanged?.Invoke(notice);
    }

    public void Dispose()
    {
        _timer.Stop();
        _services.SettingsChanged -= OnSettingsChanged;
    }
}
