using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.Core.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// The Mark up page: a start screen of recent screenshots, or the screenshot
/// being marked up (<see cref="Current"/>).
/// </summary>
/// <remarks>
/// The open markup lives here, not in the view, so leaving the page and coming
/// back keeps unsaved marks, as the Editor page keeps its edit. Unsaved work is
/// only discarded after the user confirms (Close, or opening another picture).
/// </remarks>
public sealed partial class MarkupViewModel(AppServices services) : ObservableObject, IUnsavedChanges
{
    private const int RecentCount = 12;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicture))]
    private AnnotateViewModel? _current;

    public bool HasPicture => Current is not null;
    public ObservableCollection<ClipItemViewModel> RecentScreenshots { get; } = [];

    /// <summary>Refreshes the start screen. Skipped while a picture is open, as nothing there shows it.</summary>
    public void RefreshRecent()
    {
        if (HasPicture)
            return;
        RecentScreenshots.Clear();
        foreach (var shot in services.Clips.Query(new ClipQuery { Limit = RecentCount, Kinds = [ClipKind.Screenshot] }))
        {
            var item = new ClipItemViewModel(shot);
            if (!item.IsMissing)
                RecentScreenshots.Add(item);
        }
    }

    /// <summary>Opens a screenshot. Returns false if the user kept the current one to save it first.</summary>
    public async Task<bool> OpenAsync(ClipRecord screenshot)
    {
        if (Current?.Original.Id == screenshot.Id)
            return true; // already open: keep its marks rather than starting over
        if (!await UnsavedChanges.MayLeaveAsync(this))
            return false;
        Current = new AnnotateViewModel(services, screenshot);
        return true;
    }

    [RelayCommand]
    private async Task Pick(ClipItemViewModel? item)
    {
        if (item is not null)
            await OpenAsync(item.Record);
    }

    /// <summary>Back to the start screen.</summary>
    [RelayCommand]
    private async Task Close()
    {
        if (!await UnsavedChanges.MayLeaveAsync(this))
            return;
        Current = null;
        RefreshRecent();
    }

    // Leaving the page keeps the marks. Only closing the picture, opening another one or quitting loses them.

    bool IUnsavedChanges.HasUnsavedChanges
    {
        get
        {
            Current?.CommitText(); // text that's still being typed counts
            return Current?.HasChanges == true;
        }
    }

    string IUnsavedChanges.UnsavedText => "You marked up a screenshot and haven't saved it. Saving makes a copy next to it, and the original stays as it is.";

    async Task<bool> IUnsavedChanges.SaveChangesAsync()
    {
        if (Current is { } open)
            await open.SaveCopyCommand.ExecuteAsync(null);
        return Current?.HasChanges != true;
    }

    void IUnsavedChanges.DiscardChanges() => Current = null;
}
