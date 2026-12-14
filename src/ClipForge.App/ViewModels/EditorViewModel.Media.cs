using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>A file in the project's media bin.</summary>
public sealed record MediaBinItem(MediaRef Media, bool Used, ImageSource? Thumbnail)
{
    public string Id => Media.Id;
    public string Name => Media.Name;
    public bool IsMissing => !File.Exists(Media.Path);
    public bool CanOverlay => Media.HasVideo;

    public string KindText => Media.Kind switch
    {
        MediaKind.Image => "Picture",
        MediaKind.Gif => "GIF",
        MediaKind.Audio => "Sound",
        _ => "Video",
    };

    /// <summary>Segoe MDL2 glyph for the kind.</summary>
    public string KindGlyph => Media.Kind switch
    {
        MediaKind.Image => "",
        MediaKind.Gif => "",
        MediaKind.Audio => "",
        _ => "",
    };

    public string Details => Media.Duration > 0 && Media.Kind != MediaKind.Image
        ? $"{KindText} · {Formatting.Duration(Ticks.ToSeconds(Media.Duration))}"
        : KindText;
}

/// <summary>
/// Editor stage 2, media: the bin, importing files (video, pictures, GIFs,
/// sound) and library clips, and placing media on the timeline from buttons
/// or drag and drop.
/// </summary>
/// <remarks>
/// Files stay where they are; the project stores their paths. A file that
/// later goes missing shows as missing rather than breaking the edit.
/// </remarks>
public sealed partial class EditorViewModel
{
    /// <summary>Extensions the editor can import, by what they become.</summary>
    private static readonly string[] VideoExtensions = [".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v"];
    private static readonly string[] PictureExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"];
    private static readonly string[] SoundExtensions = [".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac", ".wma"];

    public IReadOnlyList<MediaBinItem> MediaBin
    {
        get
        {
            if (Project is not { } project)
                return [];
            var used = UsedMediaIds(project.Timeline);
            return project.Media
                .Select(m => new MediaBinItem(m, used.Contains(m.Id), m.HasVideo ? Previews.Thumbnails(m)?.At(0) : null))
                .ToList();
        }
    }

    [ObservableProperty] private bool _isImporting;
    [ObservableProperty] private bool _isPickingClips;

    /// <summary>Library clips offered by "Add from Library".</summary>
    public ObservableCollection<ClipItemViewModel> ClipPickList { get; } = [];

    [RelayCommand]
    private async Task AddFiles()
    {
        if (Project is null)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Add files to this edit",
            Multiselect = true,
            Filter = "Video, pictures and sound|" + string.Join(";", VideoExtensions.Concat(PictureExtensions).Concat(SoundExtensions).Select(e => "*" + e)) +
                     "|Video|" + string.Join(";", VideoExtensions.Select(e => "*" + e)) +
                     "|Pictures and GIFs|" + string.Join(";", PictureExtensions.Select(e => "*" + e)) +
                     "|Sound|" + string.Join(";", SoundExtensions.Select(e => "*" + e)),
        };
        if (dialog.ShowDialog() == true)
            await ImportAsync(dialog.FileNames);
    }

    /// <summary>Probes the files and adds them to the bin (one undo step). Returns the media that were added.</summary>
    public async Task<IReadOnlyList<MediaRef>> ImportAsync(IReadOnlyList<string> paths)
    {
        if (Project is null || _services.Media is null)
        {
            Message = "Adding files needs ffmpeg, which is missing from the ClipForge folder.";
            return [];
        }
        IsImporting = true;
        var added = new List<MediaRef>();
        var skipped = new List<string>();
        try
        {
            foreach (var path in paths)
            {
                var extension = Path.GetExtension(path).ToLowerInvariant();
                if (!VideoExtensions.Concat(PictureExtensions).Concat(SoundExtensions).Contains(extension))
                {
                    skipped.Add(Path.GetFileName(path));
                    continue;
                }
                // Already in the bin: reuse it instead of adding a second copy.
                if (Project?.Media.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase)) is { } existing)
                {
                    added.Add(existing);
                    continue;
                }
                try
                {
                    var info = await _services.Media.ProbeAnyAsync(path);
                    added.Add(EditProject.MediaFromProbe(path, info));
                }
                catch (Exception ex) when (ex is MediaToolException or IOException or UnauthorizedAccessException)
                {
                    skipped.Add(Path.GetFileName(path));
                }
            }
        }
        finally
        {
            IsImporting = false;
        }

        if (Project is { } project)
        {
            var fresh = added.Where(m => project.Media.All(existing => existing.Id != m.Id)).ToList();
            if (fresh.Count > 0)
            {
                Apply(fresh.Count == 1 ? "add a file" : "add files", project with { Media = [.. project.Media, .. fresh] });
                foreach (var media in fresh.Where(m => m.Kind == MediaKind.Video))
                    Playable.TryGet(media.Path, media.AudioTracks);
            }
        }
        Message = skipped.Count == 0 ? "" : $"Couldn't add {string.Join(", ", skipped)}. ClipForge can use video, pictures, GIFs and sound files.";
        return added;
    }

    [RelayCommand]
    private void ShowClipPicker()
    {
        InspectorTab = InspectorTab.Media;
        ClipPickList.Clear();
        foreach (var clip in _services.Clips.Query(new ClipQuery { Limit = 60, Kinds = [ClipKind.Clip] }))
            ClipPickList.Add(new ClipItemViewModel(clip));
        IsPickingClips = true;
    }

    [RelayCommand]
    private void AddLibraryClip(ClipItemViewModel? item)
    {
        if (item is null || Project is not { } project)
            return;
        IsPickingClips = false;
        var media = MediaFromClip(item.Record);
        if (project.Media.FirstOrDefault(m => string.Equals(m.Path, media.Path, StringComparison.OrdinalIgnoreCase)) is { } existing)
            media = existing;
        // Library clips go straight onto the main track at the nearest cut.
        var withMedia = project.Media.Any(m => m.Id == media.Id) ? project : project with { Media = [.. project.Media, media] };
        var slot = NearestCutSlot();
        var result = TimelineEdits.Insert(withMedia.Timeline, [media], slot);
        Apply("add a clip", withMedia with { Timeline = result.Timeline });
        Playable.TryGet(media.Path, media.AudioTracks);
        _ = ReadTrackNamesAsync(project.Id);
        if (result.ClipId is not null)
            SelectedIds = [result.ClipId];
    }

    /// <summary>Main track: the gap nearest the playhead (0 = before the first clip).</summary>
    private int NearestCutSlot()
    {
        var cuts = TimelineLayout.Cuts(Timeline);
        var best = 0;
        for (var i = 1; i < cuts.Count; i++)
        {
            if (Math.Abs(cuts[i] - Playhead) < Math.Abs(cuts[best] - Playhead))
                best = i;
        }
        return best;
    }

    /// <summary>"Add to timeline": pictures and video onto the main track at the nearest cut, sound onto a music track at the playhead.</summary>
    [RelayCommand]
    private void AddToTimeline(MediaBinItem? item)
    {
        if (item is null)
            return;
        Place(item.Media, item.Media.HasVideo ? "V1" : "", Playhead, NearestCutSlot());
    }

    /// <summary>"Add as overlay": over the main picture at the playhead (top-right, 40% wide).</summary>
    [RelayCommand]
    private void AddAsOverlay(MediaBinItem? item)
    {
        if (item?.Media is { HasVideo: true } media)
            Place(media, "V2", Playhead, 0);
    }

    /// <summary>Removes media the edit doesn't use from the bin (the file itself is never touched).</summary>
    [RelayCommand]
    private void RemoveFromBin(MediaBinItem? item)
    {
        if (item is null || Project is not { } project)
            return;
        if (UsedMediaIds(project.Timeline).Contains(item.Id))
        {
            Message = "That file is used in the timeline. Delete it from the timeline first.";
            return;
        }
        Apply("remove a file", project with { Media = project.Media.Where(m => m.Id != item.Id).ToList() });
    }

    public void DropMedia(string mediaId, string rowKey, long time, int slot)
    {
        if (Project?.MediaById.GetValueOrDefault(mediaId) is { } media)
            Place(media, rowKey, time, slot);
    }

    public async void DropFiles(IReadOnlyList<string> paths, string rowKey, long time, int slot)
    {
        // async void: a UI drop handler with nothing to return; ImportAsync reports its own errors.
        var media = await ImportAsync(paths);
        foreach (var item in media)
        {
            Place(item, rowKey, time, slot);
            // Later files follow the earlier ones instead of stacking on one spot.
            if (rowKey is "V1" or "A1" || rowKey.StartsWith(SoundKey, StringComparison.Ordinal))
                slot++;
            time += item.Duration > 0 ? item.Duration : TimelineEdits.DefaultStillOverlay;
        }
    }

    /// <summary>
    /// Puts media on a row: main track (V1/A1) at <paramref name="slot"/>, V2 as an overlay at
    /// <paramref name="time"/>, or a lane at <paramref name="time"/>. Sound dropped on the
    /// picture rows goes to a music track instead; pictures dropped on a lane go to V1.
    /// </summary>
    private void Place(MediaRef media, string rowKey, long time, int slot)
    {
        if (Project is not { } project)
            return;
        var timeline = project.Timeline;
        EditResult result;
        string label;
        if (!media.HasVideo)
        {
            var lane = timeline.AudioLanes.FirstOrDefault(l => l.Id == rowKey && l.Kind != AudioLaneKind.Detached);
            if (lane?.Locked == true)
            {
                LockedLane();
                return;
            }
            result = TimelineEdits.AddAudioClip(timeline, media, time, lane?.Id);
            label = "add sound";
        }
        else if (rowKey == "V2")
        {
            if (timeline.OverlaysLocked)
            {
                LockedLane();
                return;
            }
            result = TimelineEdits.AddOverlay(timeline, media, time);
            label = "add overlay";
        }
        else
        {
            if (Locked())
                return;
            result = TimelineEdits.Insert(timeline, [media], slot);
            label = "add to timeline";
        }
        if (ReferenceEquals(result.Timeline, timeline))
        {
            Message = media.HasVideo ? "That couldn't be placed there." : "That file has no sound to add.";
            return;
        }
        Apply(label, project with { Timeline = result.Timeline });
        if (result.ClipId is not null)
            SelectedIds = [result.ClipId];
    }
}
