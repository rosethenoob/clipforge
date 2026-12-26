using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ClipForge.App.Editor;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>A saved edit shown on the editor's start screen.</summary>
public sealed record RecentEdit(EditProject Project)
{
    public string Name => Project.Name;
    public string When => Formatting.When(Project.ModifiedUtc);
    public string Length => Formatting.Duration(Ticks.ToSeconds(Project.Timeline.Duration));
}

/// <summary>Which frames the timeline shows inside video clips.</summary>
public enum ThumbnailMode { Head, HeadAndTail, Continuous }

/// <summary>
/// The editor: a project (media + timeline + export settings), undo history,
/// playhead and selection. Original clips are never modified; exports are new files.
/// </summary>
/// <remarks>
/// STATE: <see cref="Project"/> is immutable and owned by an
/// <see cref="EditHistory{T}"/>. Every change is a new snapshot, which makes
/// undo/redo, autosave and "did anything change?" checks trivial.
///
/// GESTURES: a drag captures the project at mouse-down
/// (<see cref="BeginGesture"/>) and every mouse move re-applies the edit to
/// that captured state with the total delta so far, under one merge key. So
/// rounding never accumulates over hundreds of moves, and the whole drag is
/// a single undo step.
///
/// PLAYBACK is driven by the view (it owns the MediaElement); the view model
/// only holds the playhead, the play state and the rate.
/// </remarks>
public sealed partial class EditorViewModel : ObservableObject, ITimelineHost, IOpenEdit
{
    private static readonly double[] ShuttleSteps = [1, 2, 4];

    private readonly AppServices _services;
    private readonly EditProjectStore _store;
    private readonly DispatcherTimer _autosave = new() { Interval = TimeSpan.FromSeconds(10) };
    private EditHistory<EditProject>? _history;
    private EditProject? _lastSaved;
    private EditProject? _gestureBase;
    private string? _gestureKey;
    private int _gestureCount;
    private IReadOnlyList<string>? _hardwareEncoders;
    [ObservableProperty] private string _message = "";
    private bool _syncingInspector;

    public EditorViewModel(AppServices services)
    {
        _services = services;
        _store = services.Edits;
        services.Library.OpenEdit = this;
        Previews = new MediaPreviewCache(Path.Combine(services.Paths.DataRoot, "cache", "editor"), services.Media);
        _autosave.Tick += (_, _) => SaveNow();
        // Bin thumbnails arrive on worker threads.
        Previews.Updated += () => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            OnPropertyChanged(nameof(MediaBin));
            OnSoundsAnalyzed();
        });
    }

    public MediaPreviewCache Previews { get; }

    /// <summary>One-track playback copies for the preview (see PlayableMedia).</summary>
    public PlayableMedia Playable => _services.Playable;

    /// <summary>Raised with a file's path when its conversion for the preview got further, finished or needs an answer.</summary>
    public event Action<string>? ConversionChanged;

    /// <summary>One per video of the open edit that Windows can't play, by path. They go on while the edit is open.</summary>
    private readonly Dictionary<string, PlaybackLoader> _conversions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The converted copy (or its progress) for a video the preview can't play as it is. Null when it can.</summary>
    public PlaybackLoader? ConversionFor(MediaRef media)
    {
        if (!Playable.NeedsConversion(media.Path, media.VideoCodec))
            return null;
        var isNew = !_conversions.TryGetValue(media.Path, out var loader);
        if (isNew)
        {
            loader = new PlaybackLoader(Playable, _services.Log);
            loader.Changed += () => ConversionChanged?.Invoke(media.Path);
            _conversions[media.Path] = loader;
        }
        // Again when the original was replaced or the copy cleaned up since.
        if (isNew || (loader!.Step == PlaybackStep.Ready && Playable.TryGetConverted(media.Path) != loader.File))
            _ = loader!.LoadAsync(new PlaybackRequest(media.Path, media.VideoCodec, media.AudioTracks, Ticks.ToSeconds(media.Duration)) { FailedText = CantPreview });
        return loader;
    }

    /// <summary>The preview couldn't open <paramref name="file"/>. An original is converted instead, once.</summary>
    public void PlaybackFailed(MediaRef media, string file, string error)
    {
        if (ConversionFor(media) is { } conversion)
        {
            _ = conversion.PlaybackFailedAsync(file, error);
            return;
        }
        _services.Log($"The editor preview couldn't open a {(media.VideoCodec.Length > 0 ? media.VideoCodec : "video")} file: {error}");
        Playable.MarkUnplayable(media.Path); // so ConversionFor has one from now on
    }

    public const string CantPreview = "Windows can't preview this video, but you can still edit and export it.";

    /// <summary>Starts making whatever copy the preview needs, so it's ready by the time you press play.</summary>
    private void PreparePlayback(MediaRef media)
    {
        if (ConversionFor(media) is null)
            Playable.TryGet(media.Path, media.AudioTracks);
    }

    private void StopConversions()
    {
        var running = _conversions.Values.ToList();
        _conversions.Clear();
        foreach (var loader in running)
            loader.Clear();
    }

    // ---- Project & history -------------------------------------------------

    public EditProject? Project => _history?.Current;
    public bool HasProject => Project is not null;
    public Timeline Timeline => Project?.Timeline ?? new Timeline();
    public string Title => Project?.Name ?? "";
    public bool CanUndo => _history?.CanUndo == true;
    public bool CanRedo => _history?.CanRedo == true;
    public string UndoTip => _history?.UndoLabel is { } label ? $"Undo {label} (Ctrl+Z)" : "Nothing to undo";
    public string RedoTip => _history?.RedoLabel is { } label ? $"Redo {label} (Ctrl+Y)" : "Nothing to redo";

    public ObservableCollection<ClipItemViewModel> RecentClips { get; } = [];
    public ObservableCollection<RecentEdit> RecentEdits { get; } = [];
    public bool HasRecentEdits => RecentEdits.Count > 0;

    /// <summary>Raised when the timeline content changes (the view redraws and re-syncs the player).</summary>
    public event Action? TimelineChanged;

    /// <summary>Raised when the view should bring the inspector's clip tab forward.</summary>
    public event Action? InspectRequested;

    // ---- Playhead, selection, playback --------------------------------------

    [ObservableProperty] private long _playhead;
    [ObservableProperty] private IReadOnlyCollection<string> _selectedIds = Array.Empty<string>();
    [ObservableProperty] private bool _isPlaying;
    /// <summary>Shuttle rate from J/L: negative plays backward.</summary>
    [ObservableProperty] private double _shuttleRate = 1;
    /// <summary>Preview playback speed picked in the transport bar (doesn't change the edit).</summary>
    [ObservableProperty] private double _playbackSpeed = 1;
    [ObservableProperty] private long? _markIn;
    [ObservableProperty] private long? _markOut;

    public IReadOnlyList<double> PlaybackSpeeds { get; } = [0.25, 0.5, 1, 1.5, 2, 4];

    public string Timecode => Ticks.Timecode(Playhead, Timeline.Canvas.Fps);
    public string DurationText => Ticks.Timecode(Timeline.Duration, Timeline.Canvas.Fps);

    partial void OnPlayheadChanged(long value)
    {
        OnPropertyChanged(nameof(Timecode));
        // The Transition tab follows the cut nearest the playhead while nothing is selected
        // (not while playing: that would rebuild it every frame).
        if (!IsPlaying && SelectedTransitionId is null && Timeline.Clips.Count > 1)
            SyncTransitionPanel();
        // Diamonds and animated sliders follow the playhead.
        if (KeyTarget is not null)
            SyncKeyframes();
    }

    partial void OnSelectedIdsChanged(IReadOnlyCollection<string> value)
    {
        if (value.Count > 0)
            SelectedTransitionId = null;
        SyncInspector();
        // Text and captions are edited on the Text tab; follow the selection there.
        if (SelectedText is not null || SelectedCaption is not null)
            InspectorTab = InspectorTab.Text;
        else if (InspectorTab == InspectorTab.Text && value.Count > 0)
            InspectorTab = InspectorTab.Clip;
    }

    public TimelineClip? SelectedClip =>
        SelectedIds.Count == 0 ? null : Timeline.Clips.FirstOrDefault(c => SelectedIds.Contains(c.Id));

    public bool HasSelection => SelectedClip is not null;

    // ---- Timeline view options (not saved in the project) --------------------

    [ObservableProperty] private bool _snapping = true;
    [ObservableProperty] private bool _showWaveforms = true;
    [ObservableProperty] private ThumbnailMode _thumbnailMode = ThumbnailMode.Continuous;
    [ObservableProperty] private double _pixelsPerSecond = 40;
    [ObservableProperty] private double _scrollSeconds;
    [ObservableProperty] private double _timelineViewWidth = 800;

    public IReadOnlyList<ThumbnailMode> ThumbnailModes { get; } = Enum.GetValues<ThumbnailMode>();

    // ---- Frame (canvas shape, fill, safe zones) ----------------------------

    public IReadOnlyList<CanvasShape> Shapes { get; } = Enum.GetValues<CanvasShape>();
    public IReadOnlyList<FrameFill> Fills { get; } = Enum.GetValues<FrameFill>();
    public IReadOnlyList<SafeZone> SafeZoneOptions { get; } = SafeZones.All;

    [ObservableProperty] private SafeZone? _safeZone;

    public CanvasShape Shape => ExportPresets.ShapeOf(Timeline.Canvas);
    public FrameFill Fill => Timeline.Fill;
    public bool IsVerticalCanvas => Shape == CanvasShape.Vertical;
    public string CanvasText => $"{Timeline.Canvas.Width} × {Timeline.Canvas.Height}, {Timeline.Canvas.Fps:0.##} fps";

    public static string ShapeLabel(CanvasShape shape) => shape switch
    {
        CanvasShape.Vertical => "9:16",
        CanvasShape.Square => "1:1",
        CanvasShape.Portrait => "4:5",
        _ => "16:9",
    };

    [RelayCommand]
    private void SetShape(CanvasShape shape)
    {
        if (Project is not { } project)
            return;
        var source = project.Media.FirstOrDefault(m => m.HasVideo);
        var canvas = ExportPresets.CanvasFor(shape, source?.Width ?? 1920, source?.Height ?? 1080, project.Timeline.Canvas.Fps);
        Apply($"change the frame to {ShapeLabel(shape)}", project with { Timeline = project.Timeline with { Canvas = canvas } });
        if (shape != CanvasShape.Vertical)
            SafeZone = null;
    }

    [RelayCommand]
    private void SetFill(FrameFill fill)
    {
        if (Project is { } project)
            Apply("change how clips fill the frame", project with { Timeline = project.Timeline with { Fill = fill } });
    }

    public string Caption
    {
        get => Timeline.Caption;
        set
        {
            if (Project is { } project && value != project.Timeline.Caption)
                Apply("edit the caption", project with { Timeline = project.Timeline with { Caption = value } }, "caption");
        }
    }

    // ---- Inspector: selected clip --------------------------------------------

    [ObservableProperty] private double _clipZoom = 100;
    [ObservableProperty] private double _clipPanX;
    [ObservableProperty] private double _clipPanY;
    [ObservableProperty] private double _clipVolume = 100;
    [ObservableProperty] private bool _clipMuted;
    public string SelectedClipText => SelectedClip is { } clip
        ? $"{MediaName(clip)} · {Formatting.Duration(Ticks.ToSeconds(clip.Duration))}"
        : "Select a clip in the timeline to change it.";

    // Animated values (with keyframes) are set at the playhead; others change the clip's fixed value.
    partial void OnClipZoomChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Zoom, value / 100, "zoom"))
            UpdateSelected("zoom", c => c with { Motion = c.Motion with { Zoom = Math.Clamp(value / 100, 1, 8) } });
    }

    partial void OnClipPanXChanged(double value)
    {
        if (!TryKey(AnimatedProperty.PanX, value / 100, "position"))
            UpdateSelected("position", c => c with { Motion = c.Motion with { PanX = Math.Clamp(value / 100, -1, 1) } });
    }

    partial void OnClipPanYChanged(double value)
    {
        if (!TryKey(AnimatedProperty.PanY, value / 100, "position"))
            UpdateSelected("position", c => c with { Motion = c.Motion with { PanY = Math.Clamp(value / 100, -1, 1) } });
    }

    partial void OnClipVolumeChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Volume, value / 100, "volume"))
            UpdateSelected("volume", c => c with { Volume = Math.Clamp(value / 100, 0, 2) });
    }
    partial void OnClipMutedChanged(bool value) => UpdateSelected("mute", c => c with { Muted = value });

    [RelayCommand]
    private void ResetPosition()
    {
        // Also stops any zoom/pan animation: "reset" means back to the plain framing.
        UpdateSelected("reset position", c => c with
        {
            Motion = Motion.Default,
            Keyframes = Keyframes.Cleared(Keyframes.Cleared(Keyframes.Cleared(c.Keyframes, AnimatedProperty.Zoom), AnimatedProperty.PanX), AnimatedProperty.PanY),
        });
        SyncInspector();
    }

    private void UpdateSelected(string what, Func<TimelineClip, TimelineClip> change)
    {
        if (_syncingInspector || Project is not { } project || SelectedClip is not { } clip || Locked())
            return;
        var result = TimelineEdits.Update(project.Timeline, clip.Id, change);
        // One merge key per property and clip: a slider drag is one undo step.
        ApplyTimeline($"change {what}", result, $"inspect-{what}-{clip.Id}");
    }

    private void SyncInspector()
    {
        _syncingInspector = true;
        try
        {
            if (SelectedClip is { } clip)
            {
                ClipZoom = clip.Motion.Zoom * 100;
                ClipPanX = clip.Motion.PanX * 100;
                ClipPanY = clip.Motion.PanY * 100;
                ClipVolume = clip.Volume * 100;
                ClipMuted = clip.Muted;
            }
        }
        finally
        {
            _syncingInspector = false;
        }
        OnPropertyChanged(nameof(SelectedClip));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(SelectedClipText));
        SyncClipSounds();
        SyncItemPanels();
    }

    // ---- Opening and closing projects --------------------------------------

    /// <summary>Refreshes the start screen (recent clips and saved edits). Only while nothing is open.</summary>
    public void RefreshRecent()
    {
        if (HasProject)
            return;
        RecentClips.Clear();
        foreach (var clip in _services.Clips.Query(new ClipQuery { Limit = 8, Kinds = [ClipKind.Clip] }))
            RecentClips.Add(new ClipItemViewModel(clip));
        RecentEdits.Clear();
        foreach (var project in _store.Recent(6))
            RecentEdits.Add(new RecentEdit(project));
        OnPropertyChanged(nameof(HasRecentEdits));
    }

    [RelayCommand]
    private void Pick(ClipItemViewModel? item)
    {
        if (item is not null)
            Load(item.Record);
    }

    /// <summary>Starts a new edit from one library clip (Library → Edit).</summary>
    public void Load(ClipRecord clip) => LoadClips([clip]);

    /// <summary>Starts a new edit with several library clips in a row (a montage).</summary>
    public void LoadClips(IReadOnlyList<ClipRecord> clips)
    {
        if (clips.Count == 0)
            return;
        CloseProject();
        var media = clips.Select(MediaFromClip).ToList();
        var first = media[0];
        // Timeline rate follows the first clip, kept to what exports sensibly (24–60).
        var fps = Math.Clamp(first.Fps > 0 ? Math.Round(first.Fps) : 60, 24, 60);
        var canvas = new CanvasSettings
        {
            Width = ExportPresets.Even(first.Width > 0 ? first.Width : 1920),
            Height = ExportPresets.Even(first.Height > 0 ? first.Height : 1080),
            Fps = fps,
        };
        var timeline = TimelineEdits.Insert(new Timeline { Canvas = canvas }, media).Timeline;
        Open(new EditProject
        {
            Id = TimelineEdits.NewId(),
            Name = clips.Count == 1 ? clips[0].Title : $"Montage ({clips.Count} clips)",
            SourceClipId = clips[0].Id,
            // One clip is only being looked at so far. A montage is already a choice worth keeping.
            IsUntouched = clips.Count == 1,
            Media = media,
            Timeline = timeline,
        });
    }

    [RelayCommand]
    private void OpenEdit(RecentEdit? edit)
    {
        if (edit is null)
            return;
        var missing = edit.Project.Media.Where(m => !File.Exists(m.Path)).Select(m => m.Name).ToList();
        CloseProject();
        Open(edit.Project);
        if (missing.Count > 0)
            Message = $"Some files this edit uses are missing: {string.Join(", ", missing)}. Those clips can't be shown or exported.";
    }

    [RelayCommand]
    private void DeleteEdit(RecentEdit? edit)
    {
        if (edit is null)
            return;
        // Only the edit file goes; the clips it used are untouched.
        _store.Delete(edit.Project.Id);
        RefreshRecent();
    }

    private void Open(EditProject project)
    {
        StopConversions();
        _history = new EditHistory<EditProject>(project);
        _history.Changed += OnHistoryChanged;
        _lastSaved = null;
        Playhead = 0;
        MarkIn = MarkOut = null;
        SelectedIds = project.Timeline.Clips.Count > 0 ? [project.Timeline.Clips[0].Id] : Array.Empty<string>();
        Message = "";
        Progress = 0;
        SafeZone = null;
        LoadExportSettings(project.Export);
        // Start the preview copies now so they're ready by the time you press play.
        foreach (var media in project.Media.Where(m => m.Kind == MediaKind.Video && File.Exists(m.Path)))
            PreparePlayback(media);
        SaveNow();
        _autosave.Start();
        RaiseProjectChanged();
        FitTimeline();
        _ = ReadTrackNamesAsync(project.Id);
    }

    /// <summary>Saves and closes the current edit, back to the start screen.</summary>
    [RelayCommand]
    private void CloseProject()
    {
        if (_history is null)
            return;
        IsPlaying = false;
        SaveNow();
        _autosave.Stop();
        _history.Changed -= OnHistoryChanged;
        _history = null;
        StopConversions();
        SelectedIds = Array.Empty<string>();
        RaiseProjectChanged();
        RefreshRecent();
    }

    /// <summary>Leaving the editor page: stop playback and save; the edit stays open for when you come back.</summary>
    public void Leave()
    {
        IsPlaying = false;
        SaveNow();
    }

    /// <summary>ClipForge is closing: saves the edit, then ends a running export so its ffmpeg and half a file aren't left behind.</summary>
    public async Task ShutDownAsync()
    {
        Leave();
        _autosave.Stop();
        _exportCancel?.Cancel();
        if (ExportCommand.ExecutionTask is { } export)
            await export;
    }

    /// <summary>Writes the project if it changed since the last save (autosave and on leaving).</summary>
    public void SaveNow()
    {
        if (Project is not { } project || ReferenceEquals(project, _lastSaved))
            return;
        try
        {
            _store.Save(project with { ModifiedUtc = DateTime.UtcNow });
            _lastSaved = project;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't save your edit: " + ex.Message;
        }
    }

    /// <summary>A file was renamed in the Library. Not an edit, so it isn't an undo step and undo can't bring the old name back.</summary>
    public void FileMoved(string from, string to)
    {
        if (_gestureBase is { } started)
            _gestureBase = started.WithMovedFile(from, to); // a drag builds on the state it began with
        if (_history is null)
            RefreshRecent(); // the start screen holds the saved edits as they were read
        else
            _history.Amend(p => p.WithMovedFile(from, to));
    }

    private static MediaRef MediaFromClip(ClipRecord clip) => new()
    {
        Id = TimelineEdits.NewId(),
        Path = clip.FilePath,
        Kind = MediaKind.Video,
        Name = string.IsNullOrWhiteSpace(clip.Title) ? Path.GetFileNameWithoutExtension(clip.FilePath) : clip.Title,
        Duration = Ticks.FromSeconds(clip.DurationSeconds),
        Width = clip.Width,
        Height = clip.Height,
        Fps = clip.Fps,
        AudioTracks = clip.AudioTracks,
        VideoCodec = clip.VideoCodec,
    };

    public string MediaName(TimelineClip clip) =>
        Project?.MediaById.TryGetValue(clip.MediaId, out var media) == true ? media.Name : "Missing file";

    public MediaRef? MediaFor(TimelineClip clip) =>
        Project?.MediaById.TryGetValue(clip.MediaId, out var media) == true ? media : null;

    // ---- Applying edits -----------------------------------------------------

    private void Apply(string label, EditProject next, string? mergeKey = null)
    {
        if (_history is null)
            return;
        var problem = TimelineEdits.Validate(next.Timeline);
        if (problem is not null)
        {
            // An edit that breaks the timeline's rules is a bug; refuse it rather than save a broken project.
            Message = "That change couldn't be made.";
            System.Diagnostics.Debug.WriteLine("Rejected edit: " + problem);
            return;
        }
        if (ReferenceEquals(next, Project))
            return; // nothing changed, so it isn't a step to undo
        _history.Do(label, next with { IsUntouched = false }, mergeKey);
    }

    private void ApplyTimeline(string label, EditResult result, string? mergeKey = null)
    {
        if (Project is { } project && !ReferenceEquals(result.Timeline, project.Timeline))
            Apply(label, project with { Timeline = result.Timeline }, mergeKey);
    }

    private bool Locked()
    {
        // Video and audio are linked on the main track, so either lock protects the clips.
        if (!Timeline.VideoLocked && !Timeline.AudioLocked)
            return false;
        Message = "This track is locked. Unlock it in the timeline header to edit it.";
        return true;
    }

    private void OnHistoryChanged()
    {
        // Drop selections of items that no longer exist (after undo or delete).
        var ids = Timeline.Clips.Select(c => c.Id)
            .Concat(Timeline.Overlays.Select(o => o.Id))
            .Concat(Timeline.AudioLanes.SelectMany(l => l.Clips).Select(a => a.Id))
            .Concat(Timeline.Texts.Select(t => t.Id))
            .Concat(Timeline.Captions.Select(c => c.Id))
            .Concat(Timeline.Clips.SelectMany(c => c.Blurs).Select(b => b.Id))
            .ToHashSet();
        if (SelectedIds.Any(id => !ids.Contains(id)))
            SelectedIds = SelectedIds.Where(ids.Contains).ToArray();
        if (SelectedTransitionId is { } transition && Timeline.Transitions.All(t => t.AfterClipId != transition))
            SelectedTransitionId = null;
        Playhead = Math.Clamp(Playhead, 0, Math.Max(0, Timeline.Duration - 1));
        RaiseProjectChanged();
        SyncInspector();
    }

    private static readonly string[] ProjectProperties =
    [
        nameof(Project), nameof(HasProject), nameof(Timeline), nameof(Title), nameof(CanUndo), nameof(CanRedo),
        nameof(UndoTip), nameof(RedoTip), nameof(Shape), nameof(Fill), nameof(IsVerticalCanvas), nameof(CanvasText),
        nameof(Caption), nameof(Timecode), nameof(DurationText), nameof(ExportSizeText), nameof(ExportMethodText),
        nameof(VideoLocked), nameof(VideoHidden), nameof(AudioLocked), nameof(AudioMuted), nameof(MasterGainDb),
        nameof(TrackRows), nameof(RenderNeededRanges), nameof(SelectedTransition), nameof(SelectedAudio), nameof(SelectedOverlay),
        nameof(HasSelectedAudio), nameof(HasSelectedOverlay), nameof(MediaBin), nameof(CutTransitionText), nameof(RenderedRanges),
        nameof(CaptionCues), nameof(HasCaptions), nameof(CanSplitSound), nameof(SplitSoundText),
    ];

    private void RaiseProjectChanged()
    {
        foreach (var name in ProjectProperties)
            OnPropertyChanged(name);
        TimelineChanged?.Invoke();
    }

    // ---- Edit commands --------------------------------------------------------

    [RelayCommand]
    private void Undo()
    {
        if (_history?.Undo() == true)
            Message = "";
    }

    [RelayCommand]
    private void Redo()
    {
        if (_history?.Redo() == true)
            Message = "";
    }

    [RelayCommand]
    private void Split()
    {
        if (Project is null)
            return;
        // A selected lane clip or overlay under the playhead is cut instead of the main track.
        foreach (var id in SelectedIds)
        {
            // A blur on a picture or freeze frame has no length of its own to cut; cut the clip then.
            if (HasSelectedBlur && !CanTrimBlur)
                continue;
            var item = TimelineEdits.SplitItem(Timeline, id, Playhead);
            if (item.ClipId is not null)
            {
                if (ItemsLocked([id]))
                    return;
                ApplyTimeline("split", item);
                SelectedIds = [item.ClipId];
                return;
            }
        }
        if (Locked())
            return;
        var result = TimelineEdits.Split(Timeline, Playhead);
        if (result.ClipId is null)
            return;
        ApplyTimeline("split", result);
        SelectedIds = [result.ClipId];
    }

    [RelayCommand]
    private void Delete()
    {
        if (Project is null)
            return;
        if (SelectedIds.Count == 0)
        {
            // Delete with a transition selected removes the transition.
            if (SelectedTransitionId is { } transition)
                RemoveTransitionCommand.Execute(transition);
            return;
        }
        var mainIds = Timeline.Clips.Where(c => SelectedIds.Contains(c.Id)).Select(c => c.Id).ToList();
        if ((mainIds.Count > 0 && Locked()) || ItemsLocked(SelectedIds))
            return;
        if (mainIds.Count >= Timeline.Clips.Count)
        {
            Message = "An edit needs at least one clip, so the last one stays.";
            return;
        }
        var start = SelectedClip is { } first ? TimelineLayout.StartOf(Timeline, first.Id) : Playhead;
        ApplyTimeline("delete", TimelineEdits.DeleteItems(Timeline, SelectedIds));
        if (mainIds.Count == 0)
        {
            SelectedIds = Array.Empty<string>();
            return;
        }
        Seek(start);
        var next = TimelineLayout.IndexAt(Timeline, Playhead);
        SelectedIds = next >= 0 ? [Timeline.Clips[next].Id] : Array.Empty<string>();
    }

    [RelayCommand]
    private void Duplicate()
    {
        if (SelectedBlur is { } blur)
        {
            if (BlurLocked())
                return;
            var copy = TimelineEdits.DuplicateBlur(Timeline, blur.Id);
            ApplyTimeline("duplicate blur", copy);
            if (copy.ClipId is not null)
                SelectedIds = [copy.ClipId];
            return;
        }
        if (SelectedClip is not { } clip || Locked())
            return;
        var result = TimelineEdits.Duplicate(Timeline, clip.Id);
        ApplyTimeline("duplicate", result);
        if (result.ClipId is not null)
            SelectedIds = [result.ClipId];
    }

    [RelayCommand]
    private void Merge()
    {
        if (SelectedClip is not { } clip || Locked())
            return;
        var result = TimelineEdits.MergeWithNext(Timeline, clip.Id);
        if (ReferenceEquals(result.Timeline, Timeline))
        {
            Message = "Only two pieces of the same clip that follow on from each other can be joined.";
            return;
        }
        ApplyTimeline("join", result);
    }

    /// <summary>Q: the clip under the playhead now starts at the playhead.</summary>
    [RelayCommand]
    private void TrimStartToPlayhead()
    {
        var index = TimelineLayout.IndexAt(Timeline, Playhead);
        if (index < 0 || Project is not { } project || Locked())
            return;
        var clip = Timeline.Clips[index];
        var delta = Playhead - TimelineLayout.StartOf(Timeline, index);
        ApplyTimeline("trim start", TimelineEdits.TrimStart(Timeline, clip.Id, delta, project.MediaById));
        Seek(TimelineLayout.StartOf(Timeline, clip.Id));
    }

    /// <summary>W: the clip under the playhead now ends at the playhead.</summary>
    [RelayCommand]
    private void TrimEndToPlayhead()
    {
        var index = TimelineLayout.IndexAt(Timeline, Playhead);
        if (index < 0 || Project is not { } project || Locked())
            return;
        var clip = Timeline.Clips[index];
        var end = TimelineLayout.StartOf(Timeline, index) + clip.Duration;
        ApplyTimeline("trim end", TimelineEdits.TrimEnd(Timeline, clip.Id, Playhead - end, project.MediaById));
    }

    public void SetMarkIn() => MarkIn = Playhead;

    public void SetMarkOut() => MarkOut = Playhead;

    /// <summary>X: removes the section between the in and out marks.</summary>
    [RelayCommand]
    private void DeleteMarkedRange()
    {
        if (MarkIn is not { } from || MarkOut is not { } to || to <= from)
        {
            Message = "Set an in point (I) and an out point (O) first, then press X to remove what's between them.";
            return;
        }
        if (Locked())
            return;
        var result = TimelineEdits.DeleteRange(Timeline, from, to);
        if (result.Timeline.Clips.Count == 0)
        {
            Message = "That would remove everything, so nothing was cut.";
            return;
        }
        ApplyTimeline("remove section", result);
        MarkIn = MarkOut = null;
        Seek(from);
    }

    [RelayCommand]
    private void AddMarker()
    {
        if (Project is not { } project)
            return;
        var markers = project.Timeline.Markers.Where(m => m.Time != Playhead).Append(new Marker(Playhead)).OrderBy(m => m.Time).ToList();
        Apply("add marker", project with { Timeline = project.Timeline with { Markers = markers } });
    }

    // ---- Track header switches ------------------------------------------------

    public bool VideoLocked { get => Timeline.VideoLocked; set => SetTrack(value ? "lock video" : "unlock video", t => t with { VideoLocked = value }); }
    public bool VideoHidden { get => Timeline.VideoHidden; set => SetTrack(value ? "hide video" : "show video", t => t with { VideoHidden = value }); }
    public bool AudioLocked { get => Timeline.AudioLocked; set => SetTrack(value ? "lock audio" : "unlock audio", t => t with { AudioLocked = value }); }
    public bool AudioMuted { get => Timeline.AudioMuted; set => SetTrack(value ? "mute audio" : "unmute audio", t => t with { AudioMuted = value }); }

    /// <summary>Master mix level in dB, as shown in the timeline's Mix row.</summary>
    public double MasterGainDb
    {
        get => Math.Round(20 * Math.Log10(Math.Max(1e-4, Timeline.MasterGain)), 1);
        set
        {
            var gain = Math.Pow(10, Math.Clamp(value, -40, 12) / 20);
            SetTrack("change the mix level", t => t with { MasterGain = gain }, "mix");
        }
    }

    private void SetTrack(string label, Func<Timeline, Timeline> change, string? mergeKey = null)
    {
        if (Project is { } project)
            Apply(label, project with { Timeline = change(project.Timeline) }, mergeKey);
    }

    // ---- Transport ----------------------------------------------------------

    public void Seek(long time) => Playhead = Math.Clamp(time, 0, Math.Max(0, Timeline.Duration - 1));

    public void GoToEnd() => Seek(Timeline.Duration - Ticks.Frame(Timeline.Canvas.Fps));

    public void StepFrames(int frames)
    {
        IsPlaying = false;
        var frame = Ticks.Frame(Timeline.Canvas.Fps);
        Seek(Ticks.SnapToFrame(Playhead, Timeline.Canvas.Fps) + frames * frame);
    }

    public void JumpCut(int direction)
    {
        var cuts = TimelineLayout.Cuts(Timeline);
        var target = direction < 0
            ? cuts.Where(c => c < Playhead - 1000).DefaultIfEmpty(0).Max()
            : cuts.Where(c => c > Playhead + 1000).DefaultIfEmpty(Timeline.Duration).Min();
        Seek(target);
    }

    [RelayCommand]
    public void PlayPause()
    {
        if (!HasProject)
            return;
        if (IsPlaying)
        {
            IsPlaying = false;
            return;
        }
        ShuttleRate = 1;
        if (Playhead >= Timeline.Duration - Ticks.Frame(Timeline.Canvas.Fps))
            Seek(0);
        IsPlaying = true;
    }

    /// <summary>L: play forward; each extra press doubles the speed (up to 4×).</summary>
    public void ShuttleForward()
    {
        ShuttleRate = IsPlaying && ShuttleRate > 0 ? NextStep(ShuttleRate) : 1;
        IsPlaying = true;
    }

    /// <summary>J: play backward; each extra press doubles the speed.</summary>
    public void ShuttleBackward()
    {
        ShuttleRate = IsPlaying && ShuttleRate < 0 ? -NextStep(-ShuttleRate) : -1;
        IsPlaying = true;
    }

    public void ShuttleStop()
    {
        IsPlaying = false;
        ShuttleRate = 1;
    }

    private static double NextStep(double rate) => ShuttleSteps.FirstOrDefault(s => s > rate + 1e-9, ShuttleSteps[^1]);

    /// <summary>Effective preview rate (shuttle × speed menu), signed.</summary>
    public double EffectiveRate => ShuttleRate * PlaybackSpeed;

    public string RateText => IsPlaying && Math.Abs(EffectiveRate - 1) > 1e-9 ? $"{EffectiveRate:0.##}×" : "";

    partial void OnShuttleRateChanged(double value) { OnPropertyChanged(nameof(RateText)); OnPropertyChanged(nameof(EffectiveRate)); }
    partial void OnPlaybackSpeedChanged(double value) { OnPropertyChanged(nameof(RateText)); OnPropertyChanged(nameof(EffectiveRate)); }
    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(RateText));

    // ---- Timeline zoom ------------------------------------------------------

    public void ZoomTimeline(double factor, double? anchorSeconds = null)
    {
        var anchor = anchorSeconds ?? Ticks.ToSeconds(Playhead);
        var anchorX = (anchor - ScrollSeconds) * PixelsPerSecond;
        PixelsPerSecond = Math.Clamp(PixelsPerSecond * factor, 2, 2000);
        // Keep the anchor time under the same screen x.
        ScrollSeconds = Math.Max(0, anchor - anchorX / PixelsPerSecond);
    }

    /// <summary>Whole edit visible, with a little room after the end.</summary>
    public void FitTimeline()
    {
        var seconds = Math.Max(1, Ticks.ToSeconds(Timeline.Duration));
        PixelsPerSecond = Math.Clamp(TimelineViewWidth / (seconds * 1.08), 2, 2000);
        ScrollSeconds = 0;
    }

    [RelayCommand]
    private void ZoomIn() => ZoomTimeline(1.5);

    [RelayCommand]
    private void ZoomOut() => ZoomTimeline(1 / 1.5);

    [RelayCommand]
    private void ZoomFit() => FitTimeline();

    // ---- ITimelineHost --------------------------------------------------------

    public void SelectClip(string? clipId, bool additive)
    {
        if (clipId is null)
        {
            if (!additive)
                SelectedIds = Array.Empty<string>();
            return;
        }
        if (!additive)
        {
            SelectedIds = [clipId];
            return;
        }
        var set = SelectedIds.ToHashSet();
        if (!set.Remove(clipId))
            set.Add(clipId);
        SelectedIds = set.ToArray();
    }

    public void SelectClips(IReadOnlyCollection<string> clipIds) => SelectedIds = clipIds.ToArray();

    public void BeginGesture(string kind)
    {
        _gestureBase = Project;
        _gestureKey = $"{kind}-{++_gestureCount}";
        IsPlaying = false;
    }

    public void EndGesture()
    {
        _gestureBase = null;
        _gestureKey = null;
        _history?.EndMerge();
    }

    public long TrimClip(string clipId, bool startEdge, long delta)
    {
        if (_gestureBase is not { } baseProject || Locked())
            return 0;
        var result = startEdge
            ? TimelineEdits.TrimStart(baseProject.Timeline, clipId, delta, baseProject.MediaById)
            : TimelineEdits.TrimEnd(baseProject.Timeline, clipId, delta, baseProject.MediaById);
        Apply(startEdge ? "trim start" : "trim end", baseProject with { Timeline = result.Timeline }, _gestureKey);
        return result.Applied;
    }

    public void MoveClip(string clipId, int slot, bool copy)
    {
        if (Project is null || Locked())
            return;
        var index = TimelineLayout.IndexOf(Timeline, clipId);
        if (index < 0)
            return;
        if (copy)
        {
            // The duplicate sits right after the original; taking it out again
            // leaves the original list, so the slot applies unchanged.
            var duplicated = TimelineEdits.Duplicate(Timeline, clipId);
            if (duplicated.ClipId is not { } copyId)
                return;
            ApplyTimeline("copy clip", TimelineEdits.Move(duplicated.Timeline, copyId, slot));
            SelectedIds = [copyId];
            return;
        }
        // Move() indexes the list without the clip, so slots after it shift down one.
        ApplyTimeline("move clip", TimelineEdits.Move(Timeline, clipId, slot > index ? slot - 1 : slot));
        SelectedIds = [clipId];
    }

    public void Inspect(string clipId)
    {
        SelectedIds = [clipId];
        SelectedTransitionId = null;
        InspectRequested?.Invoke();
    }
}
