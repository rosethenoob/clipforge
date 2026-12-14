using System.Windows.Media.Imaging;
using ClipForge.Core.Library;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipForge.App.ViewModels;

/// <summary>One card/row in the library. Wraps an immutable <see cref="ClipRecord"/>.</summary>
public sealed partial class ClipItemViewModel(ClipRecord record) : ObservableObject
{
    private bool _thumbnailRequested;

    [ObservableProperty]
    private ClipRecord _record = record;

    public string Id => Record.Id;
    public string Title => Record.Title;
    public string Game => Record.Game;
    public string When => Formatting.When(Record.CreatedUtc);
    public string Duration => Formatting.Duration(Record.DurationSeconds);
    public string Size => Formatting.Size(Record.SizeBytes);
    public string Resolution => Formatting.Resolution(Record.Width, Record.Height, Record.Fps);
    public bool IsFavorite => Record.IsFavorite;
    public bool IsProtected => Record.IsProtected;
    /// <summary>ClipForge may not have made this file, so the user decides whether automatic cleanup may take it.</summary>
    public bool CanReleaseToCleanup => Record.Origin != ClipOrigin.ClipForge;
    public bool IsReleasedToCleanup => Record.Origin == ClipOrigin.Released;
    public bool IsMissing => Record.Status == ClipStatus.Missing;
    public bool IsRecovered => Record.Status == ClipStatus.Recovered;
    public bool IsVideo => Record.Kind != ClipKind.Screenshot;
    public string Tags => string.Join(", ", Record.Tags);

    /// <summary>
    /// Set when a search matched only what was said in this clip (its local
    /// transcript), so the card can show "Said: …" instead of leaving the
    /// user wondering why it matched.
    /// </summary>
    [ObservableProperty] private string _saidSnippet = "";
    public string KindLabel => Record.Kind switch
    {
        ClipKind.Screenshot => "Screenshot",
        ClipKind.Recording => "Session",
        ClipKind.Export => "Export",
        _ => Record.ParentId.Length > 0 ? "Extended" : "Clip",
    };

    public string AudioLabel => Record.AudioTracks switch
    {
        0 => IsVideo ? "No audio" : "",
        1 => "1 audio track",
        _ => $"{Record.AudioTracks} audio tracks (mix, game, mic, app)",
    };

    /// <summary>
    /// From the shared <see cref="ThumbnailCache"/>. Null until it's decoded
    /// (off the UI thread); the card updates when it arrives. Only cards on
    /// screen ask, because the Library grid is virtualised.
    /// </summary>
    public BitmapImage? Thumbnail
    {
        get
        {
            if (ThumbnailCache.TryGet(Record.ThumbnailPath) is { } cached)
                return cached;
            if (!_thumbnailRequested && !string.IsNullOrEmpty(Record.ThumbnailPath))
            {
                _thumbnailRequested = true;
                _ = LoadThumbnailAsync();
            }
            return null;
        }
    }

    private async System.Threading.Tasks.Task LoadThumbnailAsync()
    {
        var image = await ThumbnailCache.LoadAsync(Record.ThumbnailPath);
        // Cleared so a card shown again after the cache dropped its picture asks once more.
        _thumbnailRequested = false;
        if (image is not null)
            OnPropertyChanged(nameof(Thumbnail));
    }

    partial void OnRecordChanged(ClipRecord value)
    {
        _thumbnailRequested = false;
        OnPropertyChanged(string.Empty); // every derived property may have changed
    }
}
