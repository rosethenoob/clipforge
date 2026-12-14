using System;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;

namespace ClipForge.App.ViewModels;

/// <summary>Human-friendly formatting shared by all views.</summary>
internal static class Formatting
{
    /// <summary>A position inside a clip, e.g. "0:00.0" or "1:02:03.4". Unlike <see cref="Duration"/>, zero is shown.</summary>
    public static string Timestamp(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds, 1)));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss\.f", CultureInfo.InvariantCulture) : span.ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
    }

    /// <summary>A length for badges and details; empty for zero/unknown so the badge can hide.</summary>
    public static string Duration(double seconds)
    {
        if (seconds <= 0)
            return "";
        var span = TimeSpan.FromSeconds(Math.Round(seconds));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture) : span.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    public static string Size(long bytes) => bytes switch
    {
        <= 0 => "",
        < 1024 * 1024 => $"{bytes / 1024.0:0} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB",
    };

    public static string When(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var today = DateTime.Today;
        if (local.Date == today)
            return "Today, " + local.ToString("t", CultureInfo.CurrentCulture);
        if (local.Date == today.AddDays(-1))
            return "Yesterday, " + local.ToString("t", CultureInfo.CurrentCulture);
        return local.ToString("MMM d, yyyy  h:mm tt", CultureInfo.CurrentCulture);
    }

    public static string Resolution(int width, int height, double fps)
    {
        if (height <= 0)
            return "";
        var label = height switch
        {
            >= 2100 => "4K",
            >= 1400 => "1440p",
            >= 1060 => "1080p",
            >= 700 => "720p",
            _ => $"{height}p",
        };
        return fps > 0 ? $"{label} · {Math.Round(fps)} fps" : label;
    }

    /// <summary>
    /// Loads a thumbnail without locking the file, decoded at display size to
    /// keep memory low with hundreds of cards. Returns null on any failure.
    /// </summary>
    public static BitmapImage? Thumbnail(string path, int decodeWidth = 320)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.DecodePixelWidth = decodeWidth;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or FileFormatException)
        {
            return null;
        }
    }

    public static void OnUi(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
            action();
        else
            dispatcher.BeginInvoke(action);
    }
}
