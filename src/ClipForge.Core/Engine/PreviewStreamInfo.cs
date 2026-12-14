using System.Globalization;
using System.Text.Json.Nodes;
using ClipForge.Core.Settings;

namespace ClipForge.Core.Engine;

/// <summary>The engine's reply to "startPreview": where to find the live picture (engine/src/preview_stream.hpp).</summary>
/// <param name="TextureHandles">Global DXGI share handles, openable only on the adapter with <paramref name="AdapterLuid"/>.</param>
/// <param name="MappingName">Shared memory holding one 64-bit value, see <see cref="ReadPublished"/>.</param>
/// <param name="FrameEventName">Auto-reset event, set once per new picture.</param>
public sealed record PreviewStreamInfo(
    int Width, int Height, int Fps, long AdapterLuid, IReadOnlyList<uint> TextureHandles, string MappingName, string FrameEventName)
{
    public const int TextureCount = 3;

    public static JsonObject Request(PreviewMode mode) => new() { ["divisor"] = Divisor(mode) };

    /// <summary>The same number divides the width, the height and the frame rate.</summary>
    public static int Divisor(PreviewMode mode) => mode switch
    {
        PreviewMode.Quarter => 4,
        PreviewMode.Half => 2,
        _ => 1,
    };

    /// <summary>Returns null when the reply is incomplete, so the caller can fall back to still pictures.</summary>
    public static PreviewStreamInfo? From(JsonObject o)
    {
        var handles = o["textures"]?.AsArray().Select(t => (uint)(t?["handle"]?.GetValue<long>() ?? 0)).Where(h => h != 0).ToList() ?? [];
        var mapping = o["mapping"]?.GetValue<string>() ?? "";
        var frameEvent = o["frameEvent"]?.GetValue<string>() ?? "";
        var width = (int)(o["width"]?.GetValue<long>() ?? 0);
        var height = (int)(o["height"]?.GetValue<long>() ?? 0);
        if (handles.Count != TextureCount || mapping.Length == 0 || frameEvent.Length == 0 || width <= 0 || height <= 0)
            return null;
        var luid = ((o["adapterLuidHigh"]?.GetValue<long>() ?? 0) << 32) | (uint)(o["adapterLuidLow"]?.GetValue<long>() ?? 0);
        return new PreviewStreamInfo(width, height, (int)(o["fps"]?.GetValue<long>() ?? 0), luid, handles, mapping, frameEvent);
    }

    /// <summary>Splits the shared value into the picture's number (0 = none yet) and the texture that holds it.</summary>
    public static (long Frame, int Texture) ReadPublished(long value) => (value >> 2, (int)(value & 3));

    public string Describe() => string.Create(CultureInfo.CurrentCulture, $"{Width} × {Height}, {Fps} fps");
}
