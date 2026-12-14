namespace ClipForge.Core.Settings;

/// <summary>One quality option offered by the setup wizard.</summary>
public sealed record QualityChoice(string Label, string Detail, int Width, int Height, int Fps, QualityPreset Preset)
{
    /// <summary>The settings with this choice's size, frame rate and encoder values.</summary>
    public AppSettings ApplyTo(AppSettings settings) => settings with
    {
        Video = settings.Video with { OutputWidth = Width, OutputHeight = Height, Fps = Fps },
        Encoder = QualityPresets.Apply(settings.Encoder, Preset, Width, Height, Fps),
    };
}

/// <summary>
/// The setup wizard's quality options: a lighter one, a recommended one and a
/// sharper one, picked from what this PC can encode and the monitor's size.
/// </summary>
/// <remarks>
/// WHY THE RECOMMENDATION IS NOT THE MAXIMUM: the replay buffer lives in RAM
/// and encoding shares the GPU with the game, so the safe default is 1080p60
/// on a hardware encoder even on a 1440p or 4K monitor. Without a hardware
/// encoder the processor (x264) encodes, and 60 fps at 1080p can cost games
/// frames, so the recommendation drops to 30 fps. "Sharper" never exceeds
/// the monitor's own size: upscaling adds bitrate, not detail.
/// </remarks>
public static class SetupRecommendation
{
    public const int RecommendedIndex = 1;

    public static IReadOnlyList<QualityChoice> Choices(bool hasHardwareEncoder, int monitorWidth, int monitorHeight)
    {
        if (!hasHardwareEncoder)
        {
            return
            [
                new("Lighter", "1280 × 720 at 30 fps. Easiest on your processor.", 1280, 720, 30, QualityPreset.Low),
                new("Recommended", "1920 × 1080 at 30 fps. Your PC records with the processor, so this keeps games smooth.", 1920, 1080, 30, QualityPreset.Medium),
                new("Sharper", "1920 × 1080 at 60 fps. Smoother clips, but games may lose some frames.", 1920, 1080, 60, QualityPreset.High),
            ];
        }
        var sharper = monitorHeight >= 1440 && monitorWidth >= 2560
            ? new QualityChoice("Sharper", "2560 × 1440 at 60 fps. Sharper clips that take more space and memory.", 2560, 1440, 60, QualityPreset.High)
            : new QualityChoice("Sharper", "1920 × 1080 at 60 fps, best quality. Bigger clips.", 1920, 1080, 60, QualityPreset.Max);
        return
        [
            new("Lighter", "1920 × 1080 at 30 fps. Smaller clips, lighter on your PC.", 1920, 1080, 30, QualityPreset.Medium),
            new("Recommended", "1920 × 1080 at 60 fps. Your graphics card does the recording, so games stay smooth.", 1920, 1080, 60, QualityPreset.High),
            sharper,
        ];
    }

    /// <summary>The choice matching <paramref name="settings"/>, or the recommended one.</summary>
    public static int IndexOf(IReadOnlyList<QualityChoice> choices, AppSettings settings)
    {
        for (var i = 0; i < choices.Count; i++)
        {
            var c = choices[i];
            if (c.Width == settings.Video.OutputWidth && c.Height == settings.Video.OutputHeight && c.Fps == settings.Video.Fps &&
                c.Preset == settings.Encoder.QualityPreset)
                return i;
        }
        return RecommendedIndex;
    }

    /// <summary>"KG241Y S: 1920x1080 @ 2560,129" → (1920, 1080); (0, 0) when the label has no size.</summary>
    public static (int Width, int Height) SizeFromMonitorLabel(string label)
    {
        var match = System.Text.RegularExpressions.Regex.Match(label, @"(\d{3,5})x(\d{3,5})");
        return match.Success ? (int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                                int.Parse(match.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)) : (0, 0);
    }
}
