using ClipForge.Core.Library;
using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

/// <summary>What a render needs from the app: an encoder that works on this PC, and the text as pictures (Core can't draw text).</summary>
public sealed record RenderSetup(string VideoEncoder, IReadOnlyDictionary<string, TextImage> TextImages);

/// <summary>A finished export.</summary>
public sealed record EditExport(string Path, MediaInfo Info);

/// <summary>Turns an edit into a new file in the Exports folder and lists it in the Library.</summary>
public sealed class EditExporter(MediaTools media, ClipLibrary library, IClipIndex index)
{
    /// <param name="prepare">Only called when the edit really has to be rendered; finding an encoder can take seconds.</param>
    /// <param name="isSilent">Whether a track of a file has no sound, so a separate sound track isn't made for it.</param>
    /// <remarks>Canceling leaves no file behind. Throws whatever went wrong.</remarks>
    public async Task<EditExport> ExportAsync(EditProject project, string libraryRoot, Func<Task<RenderSetup>> prepare,
        Func<MediaRef, int, bool> isSilent, IProgress<double> progress, CancellationToken cancellationToken)
    {
        var destination = ClipPathBuilder.MakeUnique(Path.Combine(libraryRoot, "Exports", $"{ClipPathBuilder.SanitizeSegment(project.Name)} edit.mp4"));
        MediaInfo info;
        if (StreamCopy.IsPossible(project))
        {
            var clip = project.Timeline.Clips[0];
            info = await media.CutLosslessAsync(project.MediaById[clip.MediaId].Path, destination, Ticks.ToSeconds(clip.SourceIn),
                Ticks.ToSeconds(clip.Duration), mixOnly: !project.Export.SeparateSound, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        else
        {
            // Comes back to the caller's thread: isSilent may only be asked there.
            var setup = await prepare();
            var plan = TimelineRenderer.Build(project, new RenderOptions { VideoEncoder = setup.VideoEncoder, TextImages = setup.TextImages });
            var sounds = project.Export.SeparateSound
                ? SoundTracks.Stems(project, isSilent)
                    .Select(s => (s.Name, TimelineRenderer.Build(project with { Timeline = s.Timeline }, new RenderOptions { SoundOnly = true }))).ToList()
                : [];
            info = sounds.Count > 0
                ? await media.RenderSeparateAsync(plan, sounds, destination, progress, cancellationToken).ConfigureAwait(false)
                : await media.RenderAsync(plan.Arguments, plan.DurationSeconds, destination, progress, cancellationToken).ConfigureAwait(false);
        }

        var parent = project.SourceClipId is { } parentId ? index.Get(parentId) : null;
        await library.AddAsync(new FinishedFile(destination, ClipKind.Export)
        {
            Info = info,
            Game = parent?.Game ?? "",
            ParentId = project.SourceClipId ?? "",
        }, CancellationToken.None).ConfigureAwait(false);
        return new EditExport(destination, info);
    }
}
