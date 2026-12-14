using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

/// <summary>
/// Decides when an export may copy the recording instead of encoding it again.
/// </summary>
/// <remarks>
/// Copying is instant and loses nothing, but it can't apply ANY change to the picture or sound, and it can't
/// honor a quality, format or encoder choice either. Every setting added to the timeline or the export has to
/// be checked here; one that's forgotten is silently ignored in the exported file.
/// </remarks>
public static class StreamCopy
{
    /// <summary>True when the edit is one clip that's at most trimmed, and the export asks for nothing but the original.</summary>
    public static bool IsPossible(EditProject project)
    {
        var export = project.Export;
        return export.Quality == ExportQuality.Original && export.Codec == VideoCodec.H264 && export.Encoder == EncoderChoice.Auto &&
               export.Width == 0 && export.Height == 0 && export.Fps == 0 && !export.NormalizeLoudness &&
               IsUntouched(project);
    }

    private static bool IsUntouched(EditProject project)
    {
        var timeline = project.Timeline;
        if (timeline.Clips.Count != 1)
            return false;
        var clip = timeline.Clips[0];
        var media = project.MediaById.GetValueOrDefault(clip.MediaId);
        return media is { Kind: MediaKind.Video } && Math.Abs(clip.Speed - 1) < 1e-9 && clip.Motion == Motion.Default &&
               Math.Abs(clip.Volume - 1) < 1e-9 && HasRecordedSound(timeline, clip, media) &&
               string.IsNullOrWhiteSpace(timeline.Caption) && Math.Abs(timeline.MasterGain - 1) < 1e-9 &&
               !timeline.VideoHidden &&
               !clip.Reverse && !clip.Hold && clip.Keyframes is null && !clip.AudioDetached && clip.Blurs.Count == 0 &&
               timeline.Overlays.Count == 0 && timeline.AudioLanes.All(l => l.Clips.Count == 0) &&
               clip.Color is null && timeline.Texts.Count == 0 && timeline.Captions.Count == 0 &&
               timeline.Canvas.Width == ExportPresets.Even(media.Width) && timeline.Canvas.Height == ExportPresets.Even(media.Height);
    }

    /// <summary>True when the clip plays its own mix, unchanged. A file without sound has nothing to change.</summary>
    private static bool HasRecordedSound(Timeline timeline, TimelineClip clip, MediaRef media) =>
        media.AudioTracks == 0 || SoundTracks.Heard(timeline, clip, media) is [{ Index: 0, Fade: { In: 0, Out: 0 } }];
}
