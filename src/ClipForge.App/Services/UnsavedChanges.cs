using System;
using System.Threading.Tasks;

namespace ClipForge.App.Services;

/// <summary>A page with a Save button, whose edits would be lost by leaving it.</summary>
internal interface IUnsavedChanges
{
    bool HasUnsavedChanges { get; }

    /// <summary>One or two sentences for the pop-up: what was changed.</summary>
    string UnsavedText { get; }

    /// <returns>False if it couldn't be saved. The page shows why.</returns>
    Task<bool> SaveChangesAsync();

    void DiscardChanges();
}

internal enum LeaveChoice { Save, Discard, Stay }

internal static class UnsavedChanges
{
    /// <summary>Answers the pop-up in the UI checks, which have nobody to press a button.</summary>
    internal static Func<string, LeaveChoice>? AnswerForChecks { get; set; }

    /// <summary>
    /// Asks what to do with a page's edits before something that would lose them. Does what was chosen, and returns
    /// whether to go on. A save that fails counts as staying, so a mistyped shortcut never costs the other edits.
    /// </summary>
    public static async Task<bool> MayLeaveAsync(IUnsavedChanges page)
    {
        if (!page.HasUnsavedChanges)
            return true;
        switch (AnswerForChecks?.Invoke(page.UnsavedText) ?? Dialogs.AskToSave(page.UnsavedText))
        {
            case LeaveChoice.Save:
                return await page.SaveChangesAsync();
            case LeaveChoice.Discard:
                page.DiscardChanges();
                return true;
            default:
                return false;
        }
    }
}
