using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using ClipForge.Core.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>
/// Editor stage 2, voiceover: 3-2-1 countdown, record the mic while the edit
/// plays from the playhead, then place the WAV on a Voiceover track.
/// </summary>
/// <remarks>
/// Sync: playback starts when ffmpeg reports its first audio, and whatever the
/// recorder captured before playback actually started is skipped through the
/// clip's SourceIn, so the voice lines up with the picture it was spoken over.
/// Recordings are user media under the library folder and are never auto-deleted.
/// </remarks>
public sealed partial class EditorViewModel
{
    private VoiceoverRecorder? _recorder;
    private string? _voiceoverLaneId;
    private long _voiceoverStart;
    private long _voiceoverSkip;

    [ObservableProperty] private bool _isRecordingVoiceover;
    [ObservableProperty] private string _voiceoverStatus = "";
    /// <summary>3, 2, 1 before recording; 0 when no countdown is showing.</summary>
    [ObservableProperty] private int _countdown;

    /// <summary>Preview sound is off while recording so speakers don't leak into the mic.</summary>
    public bool PreviewSilenced => IsRecordingVoiceover;

    partial void OnIsRecordingVoiceoverChanged(bool value) => OnPropertyChanged(nameof(PreviewSilenced));

    /// <summary>R, or the mic button on a Voiceover track: toggles recording.</summary>
    [RelayCommand]
    private async Task RecordVoiceover(string? laneKey)
    {
        if (IsRecordingVoiceover || Countdown > 0)
        {
            await StopVoiceover();
            return;
        }
        if (Project is not { } project || _services.Media is null)
        {
            Message = "Recording a voiceover needs ffmpeg, which is missing from the ClipForge folder.";
            return;
        }
        var lane = project.Timeline.AudioLanes.FirstOrDefault(l => l.Id == laneKey && l.Kind == AudioLaneKind.Voiceover)
                   ?? project.Timeline.AudioLanes.FirstOrDefault(l => l.Kind == AudioLaneKind.Voiceover && !l.Locked);
        if (lane?.Locked == true)
        {
            LockedLane();
            return;
        }

        var recorder = new VoiceoverRecorder(_services.Media.FfmpegPath);
        string? device;
        try
        {
            device = DirectShowDevices.PickDevice(await recorder.ListMicrophonesAsync(), DefaultAudioDevice.RecordingName());
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            device = null;
        }
        if (device is null)
        {
            Message = "No microphone found. Plug one in and try again.";
            return;
        }

        if (lane is null)
        {
            var added = TimelineEdits.AddLane(Timeline, AudioLaneKind.Voiceover);
            Apply("add voiceover track", project with { Timeline = added.Timeline });
            _voiceoverLaneId = added.ClipId;
        }
        else
        {
            _voiceoverLaneId = lane.Id;
        }

        IsPlaying = false;
        // Esc or Stop during the countdown sets Countdown to 0 and cancels the take.
        for (var n = 3; n > 0; n--)
        {
            Countdown = n;
            await Task.Delay(1000);
            if (Countdown != n)
                return;
        }
        Countdown = 0;

        var folder = Path.Combine(_services.LibraryRoot, "Voiceovers", ClipPathBuilder.SanitizeSegment(Project?.Name, "Edit"));
        _voiceoverStart = Playhead;
        recorder.Started += () => System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (!IsRecordingVoiceover)
                return;
            _voiceoverSkip = recorder.Recorded.Ticks / 10; // 100 ns → µs
            VoiceoverStatus = "Recording. Press R or Stop to finish.";
            IsPlaying = true;
        });
        try
        {
            recorder.Start(device, VoiceoverRecorder.NextFileName(folder));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Message = "The microphone couldn't be started: " + ex.Message;
            return;
        }
        _recorder = recorder;
        _voiceoverSkip = 0;
        VoiceoverStatus = $"Starting {device}…";
        IsRecordingVoiceover = true;
    }

    [RelayCommand]
    private async Task StopVoiceover()
    {
        Countdown = 0;
        if (_recorder is not { } recorder)
            return;
        _recorder = null;
        IsPlaying = false;
        IsRecordingVoiceover = false;
        VoiceoverStatus = "";
        var ok = await recorder.StopAsync();
        if (!ok || recorder.OutputPath is not { } path || Project is null || _services.Media is null)
        {
            Message = "Nothing was recorded. Check that the microphone works in Windows sound settings.";
            return;
        }
        try
        {
            var media = EditProject.MediaFromProbe(path, await _services.Media.ProbeAnyAsync(path));
            if (Project is not { } project)
                return;
            var withMedia = project with { Media = [.. project.Media, media] };
            var result = TimelineEdits.AddAudioClip(withMedia.Timeline, media, _voiceoverStart, _voiceoverLaneId);
            if (result.ClipId is { } id && _voiceoverSkip > 0 && _voiceoverSkip < media.Duration)
                result = result with
                {
                    Timeline = TimelineEdits.UpdateAudioClip(result.Timeline, id, a => a with { SourceIn = _voiceoverSkip, Duration = media.Duration - _voiceoverSkip }).Timeline,
                };
            Apply("record voiceover", withMedia with { Timeline = result.Timeline });
            Message = $"Voiceover saved as {Path.GetFileName(path)}.";
        }
        catch (Exception ex) when (ex is MediaToolException or IOException)
        {
            Message = $"The voiceover was saved to {path}, but it couldn't be added: {ex.Message}";
        }
    }
}
