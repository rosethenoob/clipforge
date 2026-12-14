using System;
using System.Windows;
using System.Windows.Interop;
using ClipForge.App.Themes;
using ClipForge.Core.Appearance;

namespace ClipForge.App.Services;

/// <summary>Colors the native title bar to match the app. The bar itself stays Windows' own, with snapping and all.</summary>
internal static class WindowChrome
{
    /// <summary>Call once the window has a handle. Windows versions without an attribute ignore it.</summary>
    public static void ApplyCaption(Window window, string surfaceToken)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;
        var color = Palette.Color(surfaceToken);
        // Decides whether Windows draws the title and its buttons in white or in black.
        var enabled = ThemePalette.IsDark($"#{color.R:X2}{color.G:X2}{color.B:X2}") ? 1 : 0;
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref enabled, sizeof(int));
        var colorRef = color.R | (color.G << 8) | (color.B << 16); // COLORREF is 0x00BBGGRR
        NativeMethods.DwmSetWindowAttribute(handle, NativeMethods.DWMWA_CAPTION_COLOR, ref colorRef, sizeof(int));
    }
}
