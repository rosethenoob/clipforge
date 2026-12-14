namespace ClipForge.Core.Settings;

/// <summary>
/// Upgrades settings written by older versions. Idempotent: running it on
/// current settings changes nothing, so it can sit inside validation.
/// </summary>
/// <remarks>
/// Version 2 (Dec 2026):
///  * Game capture became the default, with a visible monitor fallback. In
///    version 1 the default was Monitor and nearly nobody changed it, so a v1
///    "Monitor" is treated as "never chose" and moved to Game. Window capture
///    and custom picks stay as they were.
///  * Game sound comes from the game's process by default, so routing tools
///    (Wave Link, VB-Cable, Voicemod) no longer produce silent clips.
///  * One optional app track became a list of up to three.
///  * Quality presets: existing encoder values are classified, so hand-tuned
///    values show up as "Custom" instead of being overwritten.
/// </remarks>
public static class SettingsMigration
{
    public const int CurrentVersion = 2;

    public static AppSettings Migrate(AppSettings input)
    {
        if (input.SchemaVersion >= CurrentVersion)
            return input;

        var apps = input.Audio.ApplicationWindowSpecs.ToList();
        if (input.Audio.CaptureApplication && !string.IsNullOrWhiteSpace(input.Audio.ApplicationWindowSpec) && apps.Count == 0)
            apps.Add(input.Audio.ApplicationWindowSpec);

        var preset = QualityPresets.Detect(input.Encoder, input.Video.OutputWidth, input.Video.OutputHeight, input.Video.Fps);

        return input with
        {
            SchemaVersion = CurrentVersion,
            Capture = input.Capture.Source == CaptureSource.Monitor
                ? input.Capture with { Source = CaptureSource.Game, FallbackToMonitor = true }
                : input.Capture,
            Audio = input.Audio with
            {
                GameAudioMode = GameAudioMode.Process,
                ApplicationWindowSpecs = apps,
                CaptureApplication = false,
                ApplicationWindowSpec = null,
            },
            Encoder = input.Encoder with { QualityPreset = preset },
        };
    }
}
