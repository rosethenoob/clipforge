using Microsoft.VisualBasic.FileIO;

namespace ClipForge.App.Services;

internal static class RecycleBin
{
    /// <summary>Moves a file to the Recycle Bin. Windows shows its own message only if that fails.</summary>
    /// <exception cref="System.OperationCanceledException">The user cancelled in that message.</exception>
    public static void Send(string path) =>
        FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
}
