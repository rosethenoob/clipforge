using System.Globalization;
using System.Text;

namespace ClipForge.Core.Media;

public enum AspectPreset
{
    /// <summary>Keep the source framing.</summary>
    Original,
    /// <summary>9:16 portrait for Shorts/TikTok/Reels.</summary>
    Vertical,
    /// <summary>1:1.</summary>
    Square,
}

public enum VerticalFill
{
    /// <summary>Crop a 9:16 window out of the gameplay (no bars).</summary>
    Crop,
    /// <summary>Whole frame centred over a blurred, zoomed copy of itself.</summary>
    BlurredBackground,
}

public enum ExportQuality
{
    /// <summary>As good as the recording: copied when nothing changed, else encoded at the best level.</summary>
    Original,
    High,
    Medium,
    Small,
}

/// <summary>Normalised crop rectangle; 0..1 of the source frame.</summary>
public sealed record CropRect(double X, double Y, double Width, double Height)
{
    public static readonly CropRect Full = new(0, 0, 1, 1);
}

public sealed record ExportRequest
{
    public required string Source { get; init; }
    public required string Destination { get; init; }
    public double StartSeconds { get; init; }
    public required double EndSeconds { get; init; }
    public CropRect Crop { get; init; } = CropRect.Full;
    public AspectPreset Aspect { get; init; } = AspectPreset.Original;
    public VerticalFill Fill { get; init; } = VerticalFill.Crop;
    /// <summary>Horizontal position of the vertical crop window, 0 (left) .. 1 (right).</summary>
    public double VerticalCropCenter { get; init; } = 0.5;
    /// <summary>Output height for portrait/square exports (width derived).</summary>
    public int TargetHeight { get; init; } = 1920;
    public ExportQuality Quality { get; init; } = ExportQuality.High;
    /// <summary>Per-track gain (track 1..6 of the engine layout). 0 = muted; missing entries = 1.</summary>
    public IReadOnlyList<double> TrackVolumes { get; init; } = [1, 1, 1, 1];
    /// <summary>When true, the export mixes tracks 2 and up with these volumes instead of using track 1.</summary>
    public bool RemixTracks { get; init; }
    public string? Caption { get; init; }
    public int SourceAudioTrackCount { get; init; } = 4;
}

/// <summary>
/// Turns an <see cref="ExportRequest"/> into an ffmpeg argument list. Kept
/// separate from process handling so the filter graphs are unit-testable.
/// </summary>
/// <remarks>
/// Exports always re-encode with libx264 + AAC: maximum compatibility for
/// sharing, and independent of whatever GPU encoder recorded the clip. The
/// original clip is never modified; the destination is always a new file.
/// </remarks>
public static class ExportCommandBuilder
{
    public static List<string> Build(ExportRequest request)
    {
        var duration = Math.Max(0.1, request.EndSeconds - request.StartSeconds);
        var arguments = new List<string>
        {
            "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:1", "-nostats",
            "-ss", MediaTools.Seconds(request.StartSeconds), "-i", request.Source,
            "-t", MediaTools.Seconds(duration),
        };

        var audioFilter = new StringBuilder();
        var audioLabel = AppendAudioFilter(audioFilter, request);
        // Chains are joined with ';' — a trailing separator would make ffmpeg
        // parse an empty filter and fail, hence no separators inside parts.
        var graph = audioFilter.Length == 0 ? BuildVideoFilter(request) : BuildVideoFilter(request) + ";" + audioFilter;

        arguments.AddRange(["-filter_complex", graph, "-map", "[vout]"]);
        if (audioLabel is not null)
            arguments.AddRange(["-map", audioLabel]);

        var (crf, preset) = request.Quality switch
        {
            ExportQuality.Medium => ("23", "medium"),
            ExportQuality.Small => ("28", "medium"),
            _ => ("18", "slow"),
        };
        arguments.AddRange(["-c:v", "libx264", "-preset", preset, "-crf", crf, "-pix_fmt", "yuv420p"]);
        if (audioLabel is not null)
            arguments.AddRange(["-c:a", "aac", "-b:a", "192k"]);
        arguments.AddRange(["-movflags", "+faststart"]);
        return arguments;
    }

    private static string BuildVideoFilter(ExportRequest request)
    {
        var crop = request.Crop;
        var baseCrop = crop == CropRect.Full
            ? ""
            : $"crop=iw*{F(crop.Width)}:ih*{F(crop.Height)}:iw*{F(crop.X)}:ih*{F(crop.Y)},";

        var height = Even(request.TargetHeight);
        switch (request.Aspect)
        {
            case AspectPreset.Vertical when request.Fill == VerticalFill.BlurredBackground:
            {
                var width = Even(height * 9 / 16);
                // Background: scale to fill 9:16 and blur. Foreground: whole
                // frame fitted to width. Overlay centred. Never stretched.
                return $"[0:v]{baseCrop}split=2[bgsrc][fgsrc];" +
                       $"[bgsrc]scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},boxblur=20:2[bg];" +
                       $"[fgsrc]scale={width}:-2[fg];" +
                       $"[bg][fg]overlay=(W-w)/2:(H-h)/2{CaptionFilter(request)}[vout]";
            }
            case AspectPreset.Vertical:
            {
                var width = Even(height * 9 / 16);
                var center = Math.Clamp(request.VerticalCropCenter, 0, 1);
                // Crop a 9:16 window (full height) at the chosen horizontal
                // position, then scale. Aspect preserved by construction.
                return $"[0:v]{baseCrop}crop=ih*9/16:ih:(iw-ih*9/16)*{F(center)}:0,scale={width}:{height}{CaptionFilter(request)}[vout]";
            }
            case AspectPreset.Square:
            {
                var size = Even(Math.Min(height, 1080));
                return $"[0:v]{baseCrop}crop=min(iw\\,ih):min(iw\\,ih),scale={size}:{size}{CaptionFilter(request)}[vout]";
            }
            default:
                return $"[0:v]{baseCrop}scale=trunc(iw/2)*2:trunc(ih/2)*2{CaptionFilter(request)}[vout]";
        }
    }

    private static string? AppendAudioFilter(StringBuilder filter, ExportRequest request)
    {
        if (request.SourceAudioTrackCount <= 0)
            return null;

        if (!request.RemixTracks || request.SourceAudioTrackCount < 3)
        {
            var gain = request.TrackVolumes.Count > 0 ? request.TrackVolumes[0] : 1.0;
            filter.Append(CultureInfo.InvariantCulture, $"[0:a:0]volume={F(gain)}[aout]");
            return "[aout]";
        }

        // Remix from isolated tracks (2 = game, 3 = mic, 4-6 = apps) so the
        // user can e.g. mute their mic while keeping game audio.
        var inputs = new List<string>();
        for (var track = 1; track < Math.Min(request.SourceAudioTrackCount, 6); track++)
        {
            var gain = track < request.TrackVolumes.Count ? request.TrackVolumes[track] : 1.0;
            if (gain <= 0)
                continue;
            filter.Append(CultureInfo.InvariantCulture, $"[0:a:{track}]volume={F(gain)}[a{track}];");
            inputs.Add($"[a{track}]");
        }
        if (inputs.Count == 0)
            return null; // everything muted -> export without audio
        filter.Append(string.Concat(inputs));
        filter.Append(CultureInfo.InvariantCulture, $"amix=inputs={inputs.Count}:normalize=0[aout]");
        return "[aout]";
    }

    private static string CaptionFilter(ExportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Caption))
            return "";
        // drawtext escaping: backslash, colon, quote and percent are special.
        var text = request.Caption.Trim()
            .Replace("\\", "\\\\\\\\")
            .Replace(":", "\\:")
            .Replace("'", "’")
            .Replace("%", "\\%");
        return $",drawtext=font='Segoe UI':text='{text}':fontcolor=white:fontsize=h/18:borderw=3:bordercolor=black@0.8:x=(w-text_w)/2:y=h*0.08";
    }

    private static string F(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    private static int Even(int value) => Math.Max(2, value & ~1);
}


