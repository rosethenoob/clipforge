using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;

namespace ClipForge.App.Services;

/// <summary>Puts files on the clipboard the way File Explorer's Copy does, so they paste into chats, mail and folders.</summary>
internal static class ClipboardFiles
{
    /// <returns>How many files were copied. 0 = none of them exist, or another app holds the clipboard.</returns>
    public static int Copy(IEnumerable<string> paths)
    {
        var existing = paths.Where(File.Exists).ToArray();
        if (existing.Length == 0)
            return 0;
        var files = new StringCollection();
        files.AddRange(existing);
        try
        {
            Clipboard.SetFileDropList(files); // WPF keeps trying for a second if the clipboard is busy
            return existing.Length;
        }
        catch (ExternalException)
        {
            return 0;
        }
    }
}
