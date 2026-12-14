using System.Globalization;

namespace ClipForge.Core.Media;

/// <summary>Momentary loudness (EBU R128 "M", a 400 ms window) at a point in a recording.</summary>
public readonly record struct LoudnessSample(double Seconds, double Lufs);

/// <summary>A stretch of a recording that is clearly louder than the rest of it.</summary>
/// <param name="PeakSeconds">Where it was loudest; used as the moment, like a bookmark.</param>
/// <param name="LouderByDb">How far the peak is above the recording's typical level.</param>
/// <param name="LengthSeconds">How long it stayed above the threshold.</param>
public sealed record LoudMoment(double PeakSeconds, double LouderByDb, double LengthSeconds);

/// <summary>
/// What <see cref="LoudMoments.Find"/> concluded. <see cref="TypicalLufs"/> is
/// null when the recording had too few seconds with sound to judge at all,
/// so the UI can say "too short or quiet" instead of "nothing stood out".
/// </summary>
public sealed record LoudMomentsResult(IReadOnlyList<LoudMoment> Moments, double? TypicalLufs);

/// <summary>
/// Highlight suggestions from sound alone: shouting, explosions, a sudden
/// burst of action. Deliberately a plain, explainable rule rather than a
/// model, so the app can say exactly why a moment was suggested:
///
///   1. Take the loudest momentary reading in every second.
///   2. The recording's "typical" level is the 25th percentile of the seconds
///      with sound. A median was tried first and failed on real short
///      sessions: when the loud stretch is a big share of the recording the
///      median lands inside it and nothing stands out. The quieter quarter is
///      the background in both short and long recordings. Digital silence
///      (a muted stretch) is left out so it doesn't drag the level down.
///   3. Seconds at least <see cref="Options.ThresholdDb"/> above typical (and
///      above an absolute floor, so a near-silent recording suggests nothing)
///      are loud. Loud seconds close together form one moment.
///   4. Moments are ranked by how far their peak stands out; picks keep a
///      minimum distance apart so one long fight doesn't fill the list.
///
/// It only suggests. Nothing is saved or deleted until the user chooses.
/// </summary>
public static class LoudMoments
{
    public sealed record Options(
        double ThresholdDb = 10,
        double FloorLufs = -40,
        double MergeGapSeconds = 3,
        double MinSpacingSeconds = 30,
        int MaxCount = 8);

    /// <summary>Readings below this are digital silence (ffmpeg reports about -120).</summary>
    private const double SilenceLufs = -70;

    /// <summary>Seconds with sound needed before a typical level means anything.</summary>
    private const int MinAudibleSeconds = 3;

    /// <summary>Which share of the audible seconds is "typical" background (see step 2).</summary>
    private const double TypicalPercentile = 0.25;

    public static LoudMomentsResult Find(IReadOnlyList<LoudnessSample> samples, Options? options = null)
    {
        options ??= new Options();
        var seconds = LoudestPerSecond(samples);
        var audible = seconds.Where(s => s.Lufs > SilenceLufs).Select(s => s.Lufs).ToList();
        if (audible.Count < MinAudibleSeconds)
            return new LoudMomentsResult([], null);

        var typical = Percentile(audible, TypicalPercentile);
        var threshold = Math.Max(typical + options.ThresholdDb, options.FloorLufs);

        var moments = new List<LoudMoment>();
        LoudnessSample? peak = null;
        double start = 0, lastLoud = double.NegativeInfinity;
        void Close()
        {
            if (peak is { } p)
                moments.Add(new LoudMoment(p.Seconds, p.Lufs - typical, lastLoud - start + 1));
            peak = null;
        }
        foreach (var second in seconds)
        {
            if (second.Lufs < threshold)
                continue;
            if (second.Seconds - lastLoud > options.MergeGapSeconds)
            {
                Close();
                start = second.Seconds;
            }
            if (peak is null || second.Lufs > peak.Value.Lufs)
                peak = second;
            lastLoud = second.Seconds;
        }
        Close();

        var picked = new List<LoudMoment>();
        foreach (var moment in moments.OrderByDescending(m => m.LouderByDb))
        {
            if (picked.Count >= options.MaxCount)
                break;
            if (picked.All(p => Math.Abs(p.PeakSeconds - moment.PeakSeconds) >= options.MinSpacingSeconds))
                picked.Add(moment);
        }
        return new LoudMomentsResult(picked.OrderBy(m => m.PeakSeconds).ToList(), typical);
    }

    /// <summary>
    /// Parses ffmpeg's <c>ametadata=mode=print</c> output for <c>lavfi.r128.M</c>:
    /// a "frame:N pts:X pts_time:T" line followed by "lavfi.r128.M=V".
    /// Feed it one line at a time; it keeps the last time it saw.
    /// </summary>
    public sealed class Parser
    {
        private double _time;
        private readonly List<LoudnessSample> _samples = [];

        public IReadOnlyList<LoudnessSample> Samples => _samples;
        public double LastSeconds => _time;

        public void Add(string line)
        {
            var timeAt = line.IndexOf("pts_time:", StringComparison.Ordinal);
            if (timeAt >= 0)
            {
                if (double.TryParse(line.AsSpan(timeAt + 9).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                    _time = t;
                return;
            }
            const string key = "lavfi.r128.M=";
            if (line.StartsWith(key, StringComparison.Ordinal))
            {
                var text = line.AsSpan(key.Length).Trim();
                // "-inf" or "nan" on silence: record as silence rather than dropping, so the timeline has no holes.
                var lufs = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : -120;
                _samples.Add(new LoudnessSample(_time, lufs));
            }
        }
    }

    private static List<LoudnessSample> LoudestPerSecond(IReadOnlyList<LoudnessSample> samples)
    {
        var result = new List<LoudnessSample>();
        foreach (var group in samples.GroupBy(s => Math.Floor(s.Seconds)).OrderBy(g => g.Key))
        {
            var loudest = group.MaxBy(s => s.Lufs);
            result.Add(loudest with { Seconds = group.Key });
        }
        return result;
    }

    /// <summary>Nearest-rank percentile (0..1); sorts <paramref name="values"/> in place.</summary>
    private static double Percentile(List<double> values, double fraction)
    {
        values.Sort();
        return values[(int)Math.Clamp(Math.Floor(fraction * (values.Count - 1)), 0, values.Count - 1)];
    }
}
