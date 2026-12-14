using System.Collections.Generic;
using System.IO;
using ClipForge.Core.Library;

namespace ClipForge.App.ViewModels;

internal static class EditUse
{
    /// <summary>What to add to a delete question when saved edits need these files. Empty when none do.</summary>
    public static string Warning(ClipLibrary library, IReadOnlyCollection<string> paths)
    {
        int edits;
        try
        {
            edits = library.CountEditsUsing(paths);
        }
        catch (IOException)
        {
            return "\n\nClipForge couldn't check whether any of your edits use it.";
        }
        if (edits == 0)
            return "";
        var (what, it) = paths.Count == 1 ? ("this file", "it") : ("these files", "them");
        return $"\n\n{(edits == 1 ? "1 edit uses" : $"{edits} edits use")} {what} and won't be able to show or export {it}.";
    }
}
