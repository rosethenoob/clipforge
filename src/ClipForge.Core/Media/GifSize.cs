namespace ClipForge.Core.Media;

/// <summary>
/// The GIF sizes the Library offers. GIF stores every frame as a picture with at most 256 colors, so files grow fast;
/// smaller and fewer frames keep them shareable (Discord's free limit is 10 MB).
/// </summary>
public sealed record GifSize(string Label, int Height, int Fps)
{
    /// <summary>Longer clips are cut to their last this many seconds.</summary>
    public const int MaxSeconds = 20;

    public static IReadOnlyList<GifSize> All { get; } =
    [
        new("Small (360p, 10 fps)", 360, 10),
        new("Medium (480p, 15 fps)", 480, 15),
        new("Large (720p, 20 fps)", 720, 20),
    ];
}
