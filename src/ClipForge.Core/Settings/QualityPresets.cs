namespace ClipForge.Core.Settings;

/// <summary>
/// The Low / High / Max quality presets shown on the Settings page, and
/// detection of "Custom" when the encoder values were edited by hand.
/// </summary>
/// <remarks>
/// Presets pick the encoder values most people want without knowing what a
/// bitrate is. The bitrate scales with resolution (pixels relative to 1080p),
/// raised to 0.75: doubling the pixels doesn't need double the bits for the
/// same perceived quality, because detail per pixel shrinks as resolution
/// grows. Frame rate deliberately does NOT change the bitrate: users found it
/// surprising that picking 120 fps rewrote their preset, and a fixed bitrate
/// keeps clip sizes predictable (higher fps spreads the same bits thinner).
/// Hardware encoders use CBR here so replay memory use stays predictable.
/// </remarks>
public static class QualityPresets
{
    private const double ReferencePixels = 1920.0 * 1080.0;
    private const double ScalingExponent = 0.75;
    private const int MinMbps = 4;
    private const int MaxMbps = 150;

    public static IReadOnlyList<QualityPreset> Named { get; } = [QualityPreset.Low, QualityPreset.Medium, QualityPreset.High, QualityPreset.Max];

    /// <summary>Encoder values for a named preset at the given output size and frame rate.</summary>
    public static EncoderSettings Apply(EncoderSettings current, QualityPreset preset, int width, int height, int fps)
    {
        if (preset == QualityPreset.Custom)
            return current with { QualityPreset = QualityPreset.Custom };
        return current with
        {
            QualityPreset = preset,
            EncoderId = "",
            RateControl = RateControlMode.Cbr,
            BitrateKbps = BitrateMbps(preset, width, height, fps) * 1000,
            Preset = EncoderPreset(preset),
        };
    }

    /// <summary>The named preset these values match, or Custom.</summary>
    public static QualityPreset Detect(EncoderSettings encoder, int width, int height, int fps)
    {
        foreach (var preset in Named)
        {
            var expected = Apply(encoder, preset, width, height, fps);
            if (encoder.EncoderId == expected.EncoderId && encoder.RateControl == expected.RateControl &&
                encoder.BitrateKbps == expected.BitrateKbps && encoder.Preset == expected.Preset)
                return preset;
        }
        return QualityPreset.Custom;
    }

    public static int BitrateMbps(QualityPreset preset, int width, int height, int fps)
    {
        var baseMbps = preset switch
        {
            QualityPreset.Low => 10.0,
            QualityPreset.Medium => 20.0,
            QualityPreset.Max => 50.0,
            _ => 30.0,
        };
        _ = fps; // see remarks: frame rate intentionally doesn't scale the bitrate
        var pixels = Math.Max(1.0, (double)width * height);
        var scaled = baseMbps * Math.Pow(pixels / ReferencePixels, ScalingExponent);
        return Math.Clamp((int)Math.Round(scaled), MinMbps, MaxMbps);
    }

    private static string EncoderPreset(QualityPreset preset) => preset switch
    {
        QualityPreset.Low => "speed",
        QualityPreset.Medium => "balanced",
        QualityPreset.Max => "quality",
        _ => "balanced",
    };
}
