using System.Linq;
using System.Windows;
using ClipForge.App.Views;

namespace ClipForge.App.Services;

/// <summary>Questions and messages in the app's own style, centered on the window they belong to.</summary>
internal static class Dialogs
{
    /// <summary>Asks before doing something. True only if the action button was pressed.</summary>
    /// <param name="action">Label of the action button. Name the action ("Delete profile"), not "Yes".</param>
    /// <param name="destructive">Red action button, for anything that removes the user's work or files.</param>
    public static bool Confirm(string title, string text, string action, bool destructive = false, string cancel = "Cancel") =>
        Show(new AppDialog(title, text, action, cancel, destructive));

    /// <summary>The pop-up for unsaved changes. Closing it keeps editing.</summary>
    public static LeaveChoice AskToSave(string text)
    {
        var dialog = NewSaveDialog(text);
        Show(dialog);
        return dialog.Choice;
    }

    internal static AppDialog NewSaveDialog(string text) =>
        new("Save your changes?", text, "Save", "Keep editing", destructive: false, otherLabel: "Discard changes");

    public static void Tell(string title, string text) => Show(new AppDialog(title, text, null, "Close", false));

    /// <summary>Asks for a whole number between min and max. Null if cancelled.</summary>
    public static int? AskNumber(string title, string text, string action, int initial, int min, int max, string label)
    {
        var dialog = new AppDialog(title, text, action, "Cancel", destructive: false);
        dialog.AskForInput(initial.ToString(System.Globalization.CultureInfo.CurrentCulture), label, input =>
            int.TryParse(input, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out var value) && value >= min && value <= max
                ? null
                : $"Type a whole number from {min} to {max}.");
        return Show(dialog) ? int.Parse(dialog.Input, System.Globalization.CultureInfo.CurrentCulture) : null;
    }

    /// <summary>Opens one of the app's own dialog windows over the window in use. True if it was confirmed.</summary>
    public static bool ShowOwned(Window dialog) => Show(dialog);

    private static bool Show(Window dialog)
    {
        // The active window, so a dialog opened from the full-screen player isn't hidden behind it.
        var owner = Application.Current.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w is not OverlayWindow)
            ?? Application.Current.MainWindow;
        // A window that was never shown (or is in the tray) can't own another one.
        if (owner is { IsVisible: true } and not AppDialog)
            dialog.Owner = owner;
        else
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return dialog.ShowDialog() == true;
    }
}
