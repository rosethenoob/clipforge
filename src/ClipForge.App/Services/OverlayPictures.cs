using System;
using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.Core.Plugins;

namespace ClipForge.App.Services;

/// <summary>
/// Pictures of an input overlay with nothing pressed, for the preset list and as a stand-in on the preview.
/// </summary>
/// <remarks>
/// THREADING: <see cref="Get"/> may run on any thread and returns frozen images. It puts the pixels together
/// itself because WPF's RenderTargetBitmap needs a thread with a dispatcher, and 64 presets on the UI thread
/// would freeze the page.
/// MEMORY: only the scaled-down result is kept. The largest preset image is 2048 pixels wide.
/// </remarks>
public static class OverlayPictures
{
    private const int MaxPictureSize = 480;
    private const int BytesPerPixel = 4;

    private static readonly ConcurrentDictionary<string, BitmapSource?> Cache = new();

    /// <summary>Null if the image can't be read.</summary>
    public static BitmapSource? Get(InputOverlayPreset preset, OverlayImage image) =>
        Cache.GetOrAdd($"{image.Path}|{preset.Id}", _ => Compose(preset.Layout, image.Path));

    private static BitmapSource? Compose(InputOverlayLayout layout, string imagePath)
    {
        try
        {
            var sheet = new BitmapImage();
            sheet.BeginInit();
            sheet.CacheOption = BitmapCacheOption.OnLoad;
            sheet.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            sheet.UriSource = new Uri(imagePath);
            sheet.EndInit();
            var source = new FormatConvertedBitmap(sheet, PixelFormats.Pbgra32, null, 0);
            var pixels = new byte[source.PixelWidth * source.PixelHeight * BytesPerPixel];
            source.CopyPixels(pixels, source.PixelWidth * BytesPerPixel, 0);

            var target = new byte[layout.Width * layout.Height * BytesPerPixel];
            foreach (var element in layout.Elements)
            {
                // Shown by the engine only while a controller is connected.
                if (element.Type != OverlayElementType.GamepadId)
                    Blend(element, pixels, source.PixelWidth, source.PixelHeight, target, layout.Width, layout.Height);
            }

            BitmapSource picture = BitmapSource.Create(layout.Width, layout.Height, 96, 96, PixelFormats.Pbgra32, null, target, layout.Width * BytesPerPixel);
            var scale = (double)MaxPictureSize / Math.Max(layout.Width, layout.Height);
            if (scale < 1)
                picture = new CachedBitmap(new TransformedBitmap(picture, new ScaleTransform(scale, scale)), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            picture.Freeze();
            return picture;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Draws one element over what's already there. Both buffers hold premultiplied BGRA.</summary>
    private static void Blend(OverlayElement element, byte[] sheet, int sheetWidth, int sheetHeight, byte[] target, int width, int height)
    {
        var left = (int)Math.Round(element.X);
        var top = (int)Math.Round(element.Y);
        if (element.MouseArrow)
            left -= element.Width; // where the engine draws it, see mouseMovement in overlay_drawing.cpp
        for (var row = 0; row < element.Height; row++)
        {
            var y = top + row;
            if (y < 0 || y >= height || element.V + row >= sheetHeight)
                continue;
            for (var column = 0; column < element.Width; column++)
            {
                var x = left + column;
                if (x < 0 || x >= width || element.U + column >= sheetWidth)
                    continue;
                var from = ((element.V + row) * sheetWidth + element.U + column) * BytesPerPixel;
                var to = (y * width + x) * BytesPerPixel;
                var keep = 255 - sheet[from + 3];
                for (var channel = 0; channel < BytesPerPixel; channel++)
                    target[to + channel] = (byte)(sheet[from + channel] + target[to + channel] * keep / 255);
            }
        }
    }
}
