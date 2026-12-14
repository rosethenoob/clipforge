using System.ComponentModel;
using System.Data.Common;
using ClipForge.Core.Engine;
using ClipForge.Core.Media;

namespace ClipForge.Core;

/// <summary>
/// What to tell the user when something they asked for failed.
/// </summary>
/// <remarks>
/// Shortcuts start their work without waiting for it, so an error nobody
/// catches there makes no sound and shows no message, and in a game silence
/// reads as "it worked". Actions therefore catch everything and ask here,
/// instead of each keeping its own list of errors it expects.
/// </remarks>
public static class ErrorText
{
    /// <param name="isExplained">
    /// False when the message can't say what really happened, so the full error has to go in the log.
    /// </param>
    public static string For(Exception error, out bool isExplained)
    {
        isExplained = error is EngineCommandException or MediaToolException or IOException or UnauthorizedAccessException
            or InvalidOperationException or TimeoutException;
        return error switch
        {
            _ when isExplained => error.Message,
            Win32Exception => "One of ClipForge's own programs couldn't start. Antivirus software may be blocking it.",
            DbException => "The Library's database couldn't be updated. See the log in Diagnostics for details.",
            _ => "Something unexpected went wrong. See the log in Diagnostics for details.",
        };
    }
}
