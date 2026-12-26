using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ClipForge.App.Editor;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;
using ClipForge.Core.Editing;

namespace ClipForge.App.Views;

/// <summary>
/// The editor page's view-only work: the live preview player, live framing
/// (shape, fill, zoom, pan, caption, safe zones) and keyboard shortcuts.
/// </summary>
/// <remarks>
/// PREVIEW: one MediaElement plays whichever clip is under the playhead. While
/// playing, a 15 ms timer reads the player position, converts it to timeline
/// time and moves the playhead; at a clip's out point it jumps to the next
/// clip's in point (switching files only when the source changes, so split
/// pieces of one recording play on without a reload). Clip speed and the
/// preview-speed menu map to MediaElement.SpeedRatio.
///
/// MediaElement can't play backward, so J (reverse shuttle) steps the paused
/// player with a wall clock instead, which looks like fast scrubbing.
///
/// FRAMING is computed here with the same math as TimelineRenderer.FitFilter,
/// so the preview frame matches the export (minus the scaler's sharpness).
/// </remarks>
public partial class EditorView : UserControl
{
    private const string PlayGlyph = "";
    private const string PauseGlyph = "";

    private LanePlayback? _lanes;
    /// <summary>How far off the player may be without anyone noticing.</summary>
    private static readonly TimeSpan FirstPlaySlack = TimeSpan.FromMilliseconds(100);
    private readonly System.Diagnostics.Stopwatch _sinceStart = new();
    private TimeSpan? _startingAt;
    private bool _playedSinceOpen;
    private readonly DispatcherTimer _clock = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
    private readonly Stopwatch _wall = new();
    private EditorViewModel? _vm;
    private string? _loadedPath;
    /// <summary>File actually open in the player: the original, or its one-track playback copy.</summary>
    private string? _loadedSource;
    private int _clipIndex = -1;
    private bool _opening;
    private TimeSpan? _pendingPosition;
    /// <summary>True while playback itself moves the playhead (so the change isn't treated as a seek).</summary>
    private bool _driving;
    private bool _hadProject;
    /// <summary>The conversion shown over the picture, if any.</summary>
    private PlaybackLoader? _conversion;

    public EditorView()
    {
        InitializeComponent();
        ShortcutList.ItemsSource = EditorShortcuts.ForHelp;
        _clock.Tick += (_, _) =>
        {
            OnClock();
            UpdateLanes();
        };
        DataContextChanged += (_, e) => Attach(e.NewValue as EditorViewModel);
        Loaded += (_, _) =>
        {
            Attach(DataContext as EditorViewModel);
            Focus();
        };
        Unloaded += (_, _) =>
        {
            _clock.Stop();
            Player.Close();
            _lanes?.Close();
            _loadedPath = null;
            _loadedSource = null;
            Attach(null);
        };
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void Attach(EditorViewModel? vm)
    {
        if (ReferenceEquals(vm, _vm))
            return;
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelChanged;
            _vm.TimelineChanged -= OnTimelineChanged;
            _vm.InspectRequested -= OnInspectRequested;
            _vm.LookChanged -= LayoutFrame;
            _vm.FocusTextRequested -= OnFocusTextRequested;
            _vm.FocusCaptionRequested -= OnFocusCaptionRequested;
        }
        if (_vm is not null)
        {
            _vm.Playable.Ready -= OnPlayableReady;
            _vm.ConversionChanged -= OnConversionChanged;
        }
        _lanes?.Close();
        _lanes = null;
        _vm = vm;
        if (_vm is null)
            return;
        _lanes = new LanePlayback(_vm.Playable);
        _vm.Playable.Ready += OnPlayableReady;
        _vm.ConversionChanged += OnConversionChanged;
        _vm.PropertyChanged += OnViewModelChanged;
        _vm.TimelineChanged += OnTimelineChanged;
        _vm.InspectRequested += OnInspectRequested;
        _vm.LookChanged += LayoutFrame;
        _vm.FocusTextRequested += OnFocusTextRequested;
        _vm.FocusCaptionRequested += OnFocusCaptionRequested;
        OnTimelineChanged();
    }

    // After the Text tab has had a layout pass, so the box is visible and can take focus.
    private void OnFocusTextRequested() => Dispatcher.BeginInvoke(() => { TextContentBox.Focus(); TextContentBox.SelectAll(); }, DispatcherPriority.Input);

    private void OnFocusCaptionRequested() => Dispatcher.BeginInvoke(() => CaptionTextBox.Focus(), DispatcherPriority.Input);

    private void OnInspectRequested()
    {
        if (_vm is not null)
            _vm.InspectorTab = InspectorTab.Clip;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(EditorViewModel.Playhead) when !_driving && !(_vm?.IsPlaying ?? false):
                ShowFrameAt(_vm!.Playhead);
                break;
            case nameof(EditorViewModel.Playhead) when !_driving:
                // Seek while playing (clicked the ruler): restart from there.
                StartPlayback();
                break;
            case nameof(EditorViewModel.PreviewVideo):
                // Rendered preview: load it in its own player; null returns to live editing.
                if (_vm?.PreviewVideo is { } video)
                {
                    PreviewPlayer.Source = new Uri(video);
                    PreviewPlayer.Play();
                }
                else
                {
                    PreviewPlayer.Stop();
                    PreviewPlayer.Source = null;
                    _previewPlaying = false;
                }
                break;
            case nameof(EditorViewModel.Countdown):
                CountdownText.Text = _vm?.Countdown > 0 ? _vm.Countdown.ToString(System.Globalization.CultureInfo.CurrentCulture) : "";
                CountdownText.Visibility = _vm?.Countdown > 0 ? Visibility.Visible : Visibility.Collapsed;
                break;
            case nameof(EditorViewModel.IsPlaying):
                if (_vm!.IsPlaying)
                    StartPlayback();
                else
                    StopPlayback();
                PlayButton.Content = _vm.IsPlaying ? PauseGlyph : PlayGlyph;
                if (_vm.HasSelectedBlur)
                    LayoutFrame(); // its frame and handles hide during playback
                break;
            case nameof(EditorViewModel.ShuttleRate):
            case nameof(EditorViewModel.PlaybackSpeed):
                if (_vm!.IsPlaying)
                    StartPlayback();
                break;
            case nameof(EditorViewModel.SelectedIds):
            case nameof(EditorViewModel.IsDrawingBlur):
            case nameof(EditorViewModel.SafeZone):
                LayoutFrame();
                break;
            case nameof(EditorViewModel.HasProject):
                // HasProject is re-announced after every edit; only grab focus when an
                // edit has just been opened, or typing in the caption box loses focus.
                if (_vm!.HasProject && !_hadProject)
                    Dispatcher.BeginInvoke(() => Focus(), DispatcherPriority.Input);
                _hadProject = _vm.HasProject;
                break;
        }
    }

    private void OnTimelineChanged()
    {
        if (_vm?.Project is null)
        {
            StopPlayback();
            Player.Close();
            _loadedPath = null;
            _loadedSource = null;
            _clipIndex = -1;
            return;
        }
        // An edit changes what's under the playhead; show the new frame.
        if (_vm.IsPlaying)
            _vm.IsPlaying = false;
        ShowFrameAt(_vm.Playhead);
    }

    // ---- Showing a frame ----------------------------------------------------

    /// <summary>Loads the clip under <paramref name="time"/> and shows its frame there, paused.</summary>
    private void ShowFrameAt(long time)
    {
        if (_vm?.Project is null)
            return;
        var timeline = _vm.Timeline;
        if (timeline.Clips.Count == 0)
            return;
        var index = TimelineLayout.IndexAt(timeline, time);
        if (index < 0)
            index = timeline.Clips.Count - 1;
        Cue(index, TimelineLayout.SourceTimeAt(timeline, index, time));
    }

    /// <summary>Points the player at clip <paramref name="index"/>, source time <paramref name="sourceTime"/>.</summary>
    private void Cue(int index, long sourceTime)
    {
        var vm = _vm!;
        var clip = vm.Timeline.Clips[index];
        var media = vm.MediaFor(clip);
        _clipIndex = index;
        LayoutFrame();
        ApplyAudio(clip);
        ShowConversion(null);
        var position = TimeSpan.FromTicks(sourceTime * 10); // µs → 100 ns

        if (media is null || !File.Exists(media.Path))
        {
            Player.Source = null;
            _loadedPath = null;
            _loadedSource = null;
            PlayerMessage.Text = "This clip's file is missing, so it can't be shown.";
            return;
        }
        if (media.Kind != MediaKind.Video)
        {
            Player.Source = null;
            _loadedPath = null;
            _loadedSource = null;
            PlayerMessage.Text = "Pictures don't show in the live preview, but they're in the export.";
            return;
        }
        // Multi-track clips play from a one-track copy, or Windows plays them silently
        // (see PlayableMedia). Until the copy exists the original plays without sound.
        var conversion = vm.ConversionFor(media);
        if (conversion is { File: null })
        {
            // Without a loaded file the playhead runs on the wall clock, so the rest of the edit still plays.
            Player.Source = null;
            _loadedPath = null;
            _loadedSource = null;
            _opening = false;
            ShowConversion(conversion);
            return;
        }
        var source = conversion?.File ?? vm.Playable.TryGet(media.Path, media.AudioTracks) ?? media.Path;
        if (!string.Equals(_loadedSource, source, StringComparison.OrdinalIgnoreCase))
        {
            _loadedPath = media.Path;
            _loadedSource = source;
            _opening = true;
            _pendingPosition = position;
            PlayerMessage.Text = "";
            Player.Source = new Uri(source);
            Player.Pause(); // opens the file without playing
            return;
        }
        if (_opening)
            _pendingPosition = position;
        else if ((Player.Position - position).Duration() >= TimeSpan.FromMilliseconds(5))
            // Only real moves: an overlay drag or a lane edit re-shows the same frame many
            // times a second, and piling seeks onto a paused, scrubbing MediaElement is the
            // likeliest way it ends up playing the picture without sound.
            Player.Position = position;
    }

    /// <summary>A playback copy finished: if the clip on screen is playing silently from its original, switch over.</summary>
    private void OnPlayableReady(string originalPath) => Dispatcher.BeginInvoke(() =>
    {
        if (_vm?.Project is null || !string.Equals(_loadedPath, originalPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_loadedSource, originalPath, StringComparison.OrdinalIgnoreCase))
            return;
        ShowFrameAt(_vm.Playhead);
    });

    /// <summary>The conversion of a clip that Windows can't play got further. Only matters while it's under the playhead.</summary>
    private void OnConversionChanged(string path)
    {
        if (_vm?.Project is null || _clipIndex < 0 || _clipIndex >= _vm.Timeline.Clips.Count
            || _vm.MediaFor(_vm.Timeline.Clips[_clipIndex]) is not { } media || !string.Equals(media.Path, path, StringComparison.OrdinalIgnoreCase)
            || _vm.ConversionFor(media) is not { } conversion)
            return;
        if (conversion.File is null)
            ShowConversion(conversion);
        else if (!string.Equals(_loadedSource, conversion.File, StringComparison.OrdinalIgnoreCase))
            ShowFrameAt(_vm.Playhead);
    }

    private void ShowConversion(PlaybackLoader? conversion)
    {
        _conversion = conversion;
        ConvertPanel.Visibility = conversion is null ? Visibility.Collapsed : Visibility.Visible;
        if (conversion is null)
        {
            ConvertBar.IsIndeterminate = false;
            return;
        }
        PlayerMessage.Text = "";
        ConvertText.Text = conversion.Message;
        var busy = conversion.Step == PlaybackStep.Converting;
        ConvertBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ConvertBar.IsIndeterminate = busy && conversion.Progress <= 0;
        ConvertBar.Value = conversion.Progress;
        ConvertButton.Content = conversion.ActionText;
        ConvertButton.Visibility = conversion.ActionText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnConvertClick(object sender, RoutedEventArgs e) => _ = _conversion?.ActAsync();

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        _opening = false;
        _playedSinceOpen = false;
        PlayerMessage.Text = "";
        var position = _pendingPosition ?? TimeSpan.Zero;
        Player.Position = position;
        _pendingPosition = null;
        LayoutFrame();
        if (_vm is { IsPlaying: true } vm && vm.EffectiveRate > 0 && !CurrentNeedsWallClock())
            Play(position);
        else
            Player.Pause();
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        _opening = false;
        var error = $"0x{e.ErrorException?.HResult:X8} {e.ErrorException?.Message}";
        if (_vm is { } vm && _loadedPath is { } path && _loadedSource is { } source && vm.Project?.Media.FirstOrDefault(m => string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase)) is { } media)
        {
            // Later: changing the source from inside its own failure event leaves the MediaElement stuck.
            Dispatcher.BeginInvoke(() =>
            {
                vm.PlaybackFailed(media, source, error);
                if (ReferenceEquals(vm, _vm) && vm.Project is not null && string.Equals(_loadedSource, source, StringComparison.OrdinalIgnoreCase))
                {
                    _loadedSource = null;
                    ShowFrameAt(vm.Playhead);
                }
            });
            return;
        }
        PlayerMessage.Text = EditorViewModel.CantPreview;
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        // The file ran out before the clip's out point (rounding at the very end): move on.
        if (_vm is { IsPlaying: true })
            AdvanceToNextClip();
    }

    // ---- Playback ---------------------------------------------------------------

    private void StartPlayback()
    {
        if (_vm?.Project is null)
            return;
        ShowFrameAt(_vm.Playhead);
        _wall.Restart();
        ApplyRate();
        if (_vm.EffectiveRate > 0 && !_opening && _loadedPath is not null && !CurrentNeedsWallClock())
            Play(TimeSpan.FromTicks(TimelineLayout.SourceTimeAt(_vm.Timeline, _clipIndex, _vm.Playhead) * 10));
        else
            Player.Pause();
        _clock.Start();
    }

    /// <summary>
    /// Starts the player at <paramref name="position"/>. The first Play after a file opens begins at 0:00 whatever
    /// position was set while it was paused, so that one needs the position again once it runs.
    /// </summary>
    private void Play(TimeSpan position)
    {
        Player.Play();
        if (_playedSinceOpen)
            return;
        _playedSinceOpen = true;
        if (position <= FirstPlaySlack)
            return;
        Player.Position = position;
        _startingAt = position;
        _sinceStart.Restart();
    }

    /// <summary>True while the player still reports a moment from before <see cref="Play"/>'s jump; following it would move the playhead back.</summary>
    private bool IsStillJumping()
    {
        if (_startingAt is not { } position)
            return false;
        if (Player.Position >= position - FirstPlaySlack || _sinceStart.Elapsed > TimeSpan.FromSeconds(1))
            _startingAt = null;
        return _startingAt is not null;
    }

    private void StopPlayback()
    {
        _clock.Stop();
        Player.Pause();
        _lanes?.PauseAll();
    }

    private void ApplyRate()
    {
        if (_vm is null || _clipIndex < 0 || _clipIndex >= _vm.Timeline.Clips.Count)
            return;
        var rate = Math.Abs(_vm.EffectiveRate) * _vm.Timeline.Clips[_clipIndex].Speed;
        Player.SpeedRatio = Math.Clamp(rate, 0.0625, 16);
    }

    private void ApplyAudio(TimelineClip clip)
    {
        var vm = _vm!;
        // 0.5 is MediaElement's default and what the Library player uses, so a clip
        // sounds the same in both; full volume was much louder than the rest of Windows.
        // A keyed volume follows the playhead (LayoutFrame calls this again on every tick).
        var index = TimelineLayout.IndexOf(vm.Timeline, clip.Id);
        var offset = index < 0 ? 0 : Math.Clamp(vm.Playhead - TimelineLayout.StartOf(vm.Timeline, index), 0, clip.Duration);
        var volume = (index >= 0 ? clip.ValueAt(AnimatedProperty.Volume, offset) : clip.Volume) * vm.Timeline.MasterGain;
        // Detached sound plays from its own track, not from here, and solo can leave out some or all of a clip's sounds.
        var heard = vm.PreviewSilenced || vm.MediaFor(clip) is not { } media
            ? [] : SoundTracks.Heard(vm.Timeline, clip, media, onlySolo: SoundTracks.SoloActive(vm.Timeline));
        // Backward clips are shown frame by frame, without sound, so their separate sounds stay quiet too.
        var playing = vm.IsPlaying && vm.EffectiveRate > 0 && !_opening && !clip.Reverse;
        var separate = _lanes?.UpdateClip(clip, vm.MediaFor(clip)!, heard, offset, volume, Math.Clamp(Math.Abs(vm.EffectiveRate) * clip.Speed, 0.0625, 16), playing) == true;
        var mixFade = heard is [{ Index: 0 } mix] ? mix.Fade.GainAt(offset, clip.Duration) : 1;
        Player.Volume = separate || heard.Count == 0 ? 0 : Math.Clamp(0.5 * volume * mixFade, 0, 1);
    }

    /// <summary>Audio tracks follow the playhead while playing forward at normal direction.</summary>
    private void UpdateLanes()
    {
        if (_lanes is null || _vm?.Project is not { } project)
            return;
        var playing = _vm.IsPlaying && _vm.EffectiveRate > 0;
        _lanes.Update(project.Timeline, project.MediaById, _vm.Playhead, playing, _vm.PreviewSilenced);
        // The clip's own sounds follow along too: their fades change with the playhead, and they have players of their own.
        if (_clipIndex >= 0 && _clipIndex < project.Timeline.Clips.Count)
            ApplyAudio(project.Timeline.Clips[_clipIndex]);
    }

    private void OnClock()
    {
        if (_vm is not { IsPlaying: true, Project: not null } vm || _clipIndex < 0)
            return;
        var timeline = vm.Timeline;

        // Reverse shuttle, stills, freeze frames, backward clips and missing files: move by
        // wall clock and show the frame for each time (MediaElement can't play backward).
        if (vm.EffectiveRate < 0 || _loadedPath is null || NeedsWallClock(timeline.Clips[_clipIndex]))
        {
            var elapsed = _wall.Elapsed.TotalSeconds;
            _wall.Restart();
            var next = vm.Playhead + Ticks.FromSeconds(elapsed * vm.EffectiveRate);
            if (next <= 0 || next >= timeline.Duration)
            {
                vm.Seek(next);
                vm.IsPlaying = false;
                return;
            }
            _driving = true;
            vm.Seek(next);
            _driving = false;
            var before = _clipIndex;
            ShowFrameAt(next);
            // Left a freeze or backward clip for an ordinary one: hand back to the player.
            if (_clipIndex != before && vm.EffectiveRate > 0 && _loadedPath is not null && !CurrentNeedsWallClock())
            {
                ApplyRate();
                if (!_opening)
                    Play(TimeSpan.FromTicks(TimelineLayout.SourceTimeAt(vm.Timeline, _clipIndex, next) * 10));
            }
            LayoutFrame();
            return;
        }
        if (_opening || IsStillJumping())
            return;

        var clip = timeline.Clips[_clipIndex];
        var source = Player.Position.Ticks / 10; // 100 ns → µs
        var frame = Ticks.Frame(timeline.Canvas.Fps);
        if (source >= clip.SourceOut - frame / 2)
        {
            AdvanceToNextClip();
            return;
        }
        var start = TimelineLayout.StartOf(timeline, _clipIndex);
        var time = start + (long)((source - clip.SourceIn) / clip.Speed);
        _driving = true;
        vm.Seek(Math.Clamp(time, start, start + clip.Duration - 1));
        _driving = false;
        // Moving zoom/pan and overlays change with time; still clips skip the work.
        if (clip.Keyframes is not null || clip.Blurs.Count > 0 || vm.Timeline.Overlays.Count > 0 || vm.Timeline.Texts.Count > 0 || vm.Timeline.Captions.Count > 0)
            LayoutFrame();
    }

    private void AdvanceToNextClip()
    {
        var vm = _vm!;
        var timeline = vm.Timeline;
        var next = _clipIndex + 1;
        if (next >= timeline.Clips.Count)
        {
            _driving = true;
            vm.Seek(timeline.Duration);
            _driving = false;
            vm.IsPlaying = false;
            return;
        }
        var previous = timeline.Clips[_clipIndex];
        var clip = timeline.Clips[next];
        _driving = true;
        vm.Seek(TimelineLayout.StartOf(timeline, next));
        _driving = false;
        // Split pieces that follow on in the same file just keep playing.
        var sameFile = vm.MediaFor(previous)?.Path == vm.MediaFor(clip)?.Path;
        var contiguous = sameFile && Math.Abs(clip.SourceIn - previous.SourceOut) < Ticks.Frame(timeline.Canvas.Fps);
        if (contiguous)
        {
            _clipIndex = next;
            LayoutFrame();
            ApplyAudio(clip);
        }
        else
        {
            Cue(next, clip.SourceIn);
        }
        ApplyRate();
        _wall.Restart();
        if (!_opening && _loadedPath is not null && !NeedsWallClock(clip))
            Play(TimeSpan.FromTicks(clip.SourceIn * 10));
        else
            Player.Pause();
    }

    private static bool NeedsWallClock(TimelineClip clip) => clip.Hold || clip.Reverse;

    private bool CurrentNeedsWallClock() =>
        _vm is not null && _clipIndex >= 0 && _clipIndex < _vm.Timeline.Clips.Count && NeedsWallClock(_vm.Timeline.Clips[_clipIndex]);

    // ---- Framing --------------------------------------------------------------

    private void OnViewerSizeChanged(object sender, SizeChangedEventArgs e) => LayoutFrame();

    // ---- Panel sizes ------------------------------------------------------------

    /// <summary>Tallest the timeline grows by itself as tracks are added; after that its tracks scroll.</summary>
    private const double AutoTimelineMaxHeight = 410;
    /// <summary>What the rows above the timeline always keep: header, splitter and the smallest usable viewer.</summary>
    private const double SpaceAboveTimeline = 262;

    // The user's own sizes, for this run. Static because the page is built again on every visit. Null = automatic.
    private static double? s_timelineHeight;
    private static double? s_inspectorWidth;

    private void OnEditingAreaSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (s_inspectorWidth is { } width)
            InspectorColumn.Width = new GridLength(width);
        LimitTimeline();
    }

    private void LimitTimeline()
    {
        var available = Math.Max(TimelineRow.MinHeight, EditingArea.ActualHeight - SpaceAboveTimeline);
        if (s_timelineHeight is { } height)
        {
            TimelinePanel.MaxHeight = double.PositiveInfinity;
            TimelineRow.Height = new GridLength(Math.Min(height, available));
        }
        else
        {
            // The limit is on the panel, not the row: an Auto row measures its content without
            // a limit, and the track list would then never show its scroll bar.
            TimelinePanel.MaxHeight = Math.Min(AutoTimelineMaxHeight, available);
            TimelineRow.Height = GridLength.Auto;
        }
    }

    private void OnTimelineResizeStarted(object sender, DragStartedEventArgs e)
    {
        // The row takes a fixed height from here on, so the automatic limit has to go.
        TimelineRow.Height = new GridLength(TimelinePanel.ActualHeight);
        TimelinePanel.MaxHeight = double.PositiveInfinity;
    }

    private void OnTimelineResized(object sender, DragCompletedEventArgs e)
    {
        s_timelineHeight = TimelineRow.ActualHeight;
        LimitTimeline();
    }

    private void OnTimelineResizeReset(object sender, MouseButtonEventArgs e)
    {
        s_timelineHeight = null;
        LimitTimeline();
        e.Handled = true;
    }

    private void OnInspectorResized(object sender, DragCompletedEventArgs e) => s_inspectorWidth = InspectorColumn.ActualWidth;

    /// <summary>
    /// Sizes the frame to the timeline shape and places the picture in it
    /// (crop / fit / blur, zoom, pan) for the current clip.
    /// </summary>
    private void LayoutFrame()
    {
        if (_vm?.Project is null || ViewerHost.ActualWidth <= 0 || ViewerHost.ActualHeight <= 0)
            return;
        var canvas = _vm.Timeline.Canvas;
        var scale = Math.Min(ViewerHost.ActualWidth / canvas.Width, ViewerHost.ActualHeight / canvas.Height);
        var fw = Math.Floor(canvas.Width * scale);
        var fh = Math.Floor(canvas.Height * scale);
        Frame.Width = fw;
        Frame.Height = fh;
        FrameCanvas.Width = fw;
        FrameCanvas.Height = fh;
        SafeZoneLayer.Width = fw;
        SafeZoneLayer.Height = fh;

        CaptionPreview.Width = fw * 0.9;
        Canvas.SetLeft(CaptionPreview, fw * 0.05);
        Canvas.SetTop(CaptionPreview, fh * 0.08);
        CaptionPreview.FontSize = Math.Max(6, fh / 18);

        var clip = _clipIndex >= 0 && _clipIndex < _vm.Timeline.Clips.Count ? _vm.Timeline.Clips[_clipIndex] : null;
        var media = clip is null ? null : _vm.MediaFor(clip);
        double mw = media?.Width > 0 ? media.Width : Player.NaturalVideoWidth;
        double mh = media?.Height > 0 ? media.Height : Player.NaturalVideoHeight;
        if (mw <= 0 || mh <= 0)
            (mw, mh) = (16, 9);
        // Keyframed zoom/pan at the playhead, the same curve the export's zoompan follows.
        var clipTime = clip is null ? 0 : _vm.Playhead - TimelineLayout.StartOf(_vm.Timeline, _clipIndex);
        var motion = clip?.MotionAt(clipTime) ?? Motion.Default;
        if (clip is not null && clip.IsAnimated(AnimatedProperty.Volume))
            ApplyAudio(clip);
        var zoom = Math.Clamp(motion.Zoom, 1, 8);
        var fill = _vm.Timeline.Fill;
        var cover = Math.Max(fw / mw, fh / mh);
        var contain = Math.Min(fw / mw, fh / mh);
        var pictureScale = (fill == FrameFill.Crop ? cover : contain) * zoom;
        var pw = mw * pictureScale;
        var ph = mh * pictureScale;
        // Same placement rule as the export: centred when smaller, panned within the spare room when larger.
        var left = pw > fw ? -(pw - fw) * (0.5 + Math.Clamp(motion.PanX, -1, 1) / 2) : (fw - pw) / 2;
        var top = ph > fh ? -(ph - fh) * (0.5 + Math.Clamp(motion.PanY, -1, 1) / 2) : (fh - ph) / 2;
        Player.Width = pw;
        Player.Height = ph;
        PictureHost.Width = pw;
        PictureHost.Height = ph;
        Canvas.SetLeft(PictureHost, left);
        Canvas.SetTop(PictureHost, top);
        PictureHost.Visibility = _vm.VideoHidden ? Visibility.Hidden : Visibility.Visible;
        _picture = new Rect(left, top, pw, ph);

        BlurBackdrop.Visibility = fill == FrameFill.Blur && !_vm.VideoHidden ? Visibility.Visible : Visibility.Collapsed;
        BlurBackdrop.Width = fw;
        BlurBackdrop.Height = fh;
        ApplyLook(clip);
        BlurToolLayer.Width = fw;
        BlurToolLayer.Height = fh;
        LayoutBlurs(clip, media, mw, mh);
        LayoutOverlays(fw, fh);
        LayoutTexts(fw, fh);
    }

    // ---- Controls ---------------------------------------------------------------

    private void OnFillPicked(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is not null && FillPicker.SelectedItem is FrameFill fill && fill != _vm.Fill)
            _vm.SetFillCommand.Execute(fill);
    }

    private void OnHideSafeZone(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.SafeZone = null;
    }

    private void OnPreviousCut(object sender, RoutedEventArgs e) => _vm?.JumpCut(-1);

    private void OnNextCut(object sender, RoutedEventArgs e) => _vm?.JumpCut(1);

    private void OnFrameBack(object sender, RoutedEventArgs e) => _vm?.StepFrames(-1);

    private void OnFrameForward(object sender, RoutedEventArgs e) => _vm?.StepFrames(1);

    /// <summary>
    /// Editor shortcuts work anywhere on the page except while typing, and
    /// arrow keys stay with sliders and lists so those remain keyboard-usable.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm?.HasProject != true)
            return;
        var focused = Keyboard.FocusedElement;
        if (focused is TextBox)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        // While a rendered preview is up, Space pauses or plays it, not the hidden timeline.
        if (key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && _vm.IsWatchingPreview)
        {
            TogglePreviewPlayer();
            e.Handled = true;
            return;
        }
        if (key == Key.Escape && _vm.IsDrawingBlur)
        {
            EndBlurDrag();
            _vm.CancelBlurTool();
            e.Handled = true;
            return;
        }
        // Esc leaves a rendered preview or ends a voiceover before anything else sees it.
        if (key == Key.Escape && (_vm.IsWatchingPreview || _vm.IsRecordingVoiceover || _vm.Countdown > 0))
        {
            if (_vm.IsRecordingVoiceover || _vm.Countdown > 0)
                _vm.StopVoiceoverCommand.Execute(null);
            else
                _vm.ClosePreview();
            e.Handled = true;
            return;
        }
        var navigation = key is Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown;
        if (navigation && focused is RangeBase or ComboBox or ComboBoxItem)
            return;
        // Handling it here also stops Space from clicking whichever button has focus.
        if (EditorShortcuts.TryRun(_vm, key, Keyboard.Modifiers))
            e.Handled = true;
    }

    // ---- Stage 2: media bin, rendered preview -------------------------------

    private void OnAddTrackClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.DataContext = DataContext;
            menu.IsOpen = true;
        }
    }

    private void OnCloseClipPicker(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _vm.IsPickingClips = false;
    }

    /// <summary>Explorer files dropped on the bin: added to the edit, not placed.</summary>
    private async void OnBinDrop(object sender, DragEventArgs e)
    {
        if (_vm is not null && e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await _vm.ImportAsync(files);
    }

    /// <summary>Starts dragging a bin item onto the timeline.</summary>
    private void OnBinItemMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && sender is FrameworkElement { DataContext: MediaBinItem item } element
            && e.OriginalSource is not System.Windows.Controls.Primitives.ButtonBase)
            DragDrop.DoDragDrop(element, new DataObject(TimelineControl.MediaDragFormat, item.Id), DragDropEffects.Copy);
    }

    private bool _previewPlaying;

    private void OnPreviewOpened(object sender, RoutedEventArgs e)
    {
        PreviewPlayer.Play();
        _previewPlaying = true;
    }

    private void TogglePreviewPlayer()
    {
        if (_previewPlaying)
            PreviewPlayer.Pause();
        else
            PreviewPlayer.Play();
        _previewPlaying = !_previewPlaying;
    }

    private void OnPreviewEnded(object sender, RoutedEventArgs e)
    {
        PreviewPlayer.Stop();
        PreviewPlayer.Position = TimeSpan.Zero;
        _previewPlaying = false;
    }

    /// <summary>Player state for the snapshot run's playback check (diagnostics only).</summary>
    internal string DescribePlayback() =>
        $"vol={Player.Volume:0.00} muted={Player.IsMuted} hasAudio={Player.HasAudio} pos={Player.Position} speed={Player.SpeedRatio} " +
        $"opening={_opening} clip={_clipIndex} src={System.IO.Path.GetFileName(_loadedSource ?? "-")} preview={PreviewPlayer.Source?.ToString() ?? "-"}";
}
