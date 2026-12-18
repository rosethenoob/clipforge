using System.Text.Json;

namespace ClipForge.Core.Capture;

/// <summary>What a capture check found. All false means the game records fine.</summary>
public sealed record CaptureCheckResult(bool Black, bool Frozen, bool Silent)
{
    public bool Passed => !Black && !Frozen;

    /// <summary>A sentence for the user, or "" when the picture is fine. Silence alone isn't a capture problem.</summary>
    public string Describe(string game) => (Black, Frozen) switch
    {
        (true, _) => $"Clips of {game} would be black. Game capture can't see it, often because of its anti-cheat.",
        (_, true) => $"The picture of {game} didn't move for a few seconds. If the game was moving, game capture isn't working for it.",
        _ => "",
    };
}

/// <summary>
/// Judges a few frames taken a couple of seconds apart. Frames are gray samples of the same size (see
/// <see cref="SampleWidth"/>), so a whole screenshot never has to stay in memory.
/// </summary>
public static class CaptureCheck
{
    public const int SampleWidth = 64;
    public const int SampleHeight = 36;

    // Video black is 16, not 0, and encoders add a little noise. Anything brighter than this on more than 1% of the
    // picture is real content: a dark game scene still has its HUD.
    private const byte BlackLevel = 24;
    private const double BrightShareForContent = 0.01;

    // Average change per sample between two frames, out of 255. A game in motion changes far more; even a menu
    // usually has an animated background. Encoding noise in a frozen frame stays well under this.
    private const double MovingDifference = 0.5;

    public static CaptureCheckResult Judge(IReadOnlyList<byte[]> frames, bool gameSilent)
    {
        if (frames.Count == 0)
            throw new ArgumentException("A check needs at least one frame.", nameof(frames));
        var black = frames.All(IsBlack);
        var frozen = !black && frames.Count > 1 && frames.Zip(frames.Skip(1)).All(pair => Difference(pair.First, pair.Second) < MovingDifference);
        return new CaptureCheckResult(black, frozen, gameSilent);
    }

    public static bool IsBlack(byte[] luma) =>
        luma.Count(value => value > BlackLevel) <= luma.Length * BrightShareForContent;

    public static double Difference(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return double.MaxValue; // frames of different sizes: the game changed mode, so it isn't frozen
        long total = 0;
        for (var i = 0; i < a.Length; i++)
            total += Math.Abs(a[i] - b[i]);
        return (double)total / a.Length;
    }
}

/// <summary>
/// Notices game capture that never attaches: a game has been in front for a while and the hook still sees nothing.
/// Anti-cheat that blocks the hook looks exactly like this. Fed every couple of seconds; pure, so it's easy to test.
/// </summary>
public sealed class BlockedCaptureTracker
{
    /// <summary>
    /// Long enough for a game to load and the hook to attach (it usually takes a few seconds), short enough that the
    /// user hears about it before the first clip that matters.
    /// </summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private string? _game;
    private DateTime _sinceUtc;
    private string? _reported;

    /// <param name="foregroundGame">The executable of the large window in front, or null for the desktop or an app.</param>
    /// <param name="hooked">Whether game capture is attached to a game right now.</param>
    /// <returns>The executable to warn about, once per game until it's played again.</returns>
    public string? Update(DateTime nowUtc, string? foregroundGame, bool hooked)
    {
        if (hooked || foregroundGame is null)
        {
            // Hooked: whatever was blocked works now. Nothing in front: wait for the game to come back, but keep
            // the time it was already in front, so alt-tabbing doesn't restart the wait.
            if (hooked)
                _game = _reported = null;
            return null;
        }
        if (!string.Equals(_game, foregroundGame, StringComparison.OrdinalIgnoreCase))
        {
            _game = foregroundGame;
            _sinceUtc = nowUtc;
            _reported = null;
        }
        if (_reported is not null || nowUtc - _sinceUtc < Patience)
            return null;
        return _reported = foregroundGame;
    }
}

/// <summary>
/// Remembers which games were checked, and which warnings the user turned off, in a small JSON file next to the
/// settings. Executable names are compared without case.
/// </summary>
public sealed class CaptureCheckStore(string path)
{
    private sealed record Saved(Dictionary<string, CaptureCheckResult> Checked, HashSet<string> Quiet);

    private Saved? _saved;

    public bool WasChecked(string executable) => Load().Checked.ContainsKey(executable);

    public CaptureCheckResult? ResultFor(string executable) => Load().Checked.GetValueOrDefault(executable);

    public void Remember(string executable, CaptureCheckResult result)
    {
        Load().Checked[executable] = result;
        Save();
    }

    /// <summary>True when the user asked not to be warned about this game again.</summary>
    public bool IsQuiet(string executable) => Load().Quiet.Contains(executable);

    public void Quiet(string executable)
    {
        Load().Quiet.Add(executable);
        Save();
    }

    private Saved Load()
    {
        if (_saved is not null)
            return _saved;
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { Checked: not null, Quiet: not null } saved)
                return _saved = new Saved(new(saved.Checked, StringComparer.OrdinalIgnoreCase), new(saved.Quiet, StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged file only means games get checked again.
        }
        return _saved = new Saved(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(_saved));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not saved: the check runs again next time. Not worth bothering the user.
        }
    }
}
