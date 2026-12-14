using ClipForge.Core.Media;

namespace ClipForge.Tests;

/// <summary>ffmpeg for the tests that use the real one.</summary>
internal static class Ffmpeg
{
    private static readonly MediaTools? Found = MediaTools.Locate(AppContext.BaseDirectory);

    public static string? Missing => Found is null ? "ffmpeg isn't on PATH." : null;

    /// <summary>Only for tests marked <see cref="FfmpegFactAttribute"/>: the others run without ffmpeg too, where this is null.</summary>
    public static MediaTools Tools => Found!;
}

/// <summary>A test that's reported as skipped without ffmpeg, so a run that checked less than usual doesn't look complete.</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute() => Skip = Ffmpeg.Missing;
}

/// <inheritdoc cref="FfmpegFactAttribute"/>
[AttributeUsage(AttributeTargets.Method)]
public sealed class FfmpegTheoryAttribute : TheoryAttribute
{
    public FfmpegTheoryAttribute() => Skip = Ffmpeg.Missing;
}
