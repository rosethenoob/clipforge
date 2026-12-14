using System.Globalization;
using System.Text;
using ClipForge.Core.Media;

namespace ClipForge.Core.Editing;

/// <summary>An ffmpeg command for a render: arguments (output path appended by the caller) and the output length.</summary>
public sealed record RenderPlan(IReadOnlyList<string> Arguments, double DurationSeconds, string VideoEncoder);

/// <summary>Per-render choices that aren't part of the saved project.</summary>
public sealed record RenderOptions
{
    /// <summary>ffmpeg encoder name (libx264, h264_amf, ...), already checked to work.</summary>
    public string VideoEncoder { get; init; } = "libx264";
    /// <summary>Low-resolution, fastest-settings render for the quick preview.</summary>
    public bool Preview { get; init; }
    public int PreviewWidth { get; init; } = 640;
    /// <summary>Only the sound, for one track of an export with separate sounds. No picture is decoded or encoded.</summary>
    public bool SoundOnly { get; init; }
    /// <summary>
    /// Pictures of every visible text item and caption, keyed by item id. Core
    /// can't draw text, so the app renders them (with the same code as the live
    /// preview) before building the command. A missing entry is an error.
    /// </summary>
    public IReadOnlyDictionary<string, TextImage> TextImages { get; init; } = new Dictionary<string, TextImage>();
}

/// <summary>A pre-rendered text picture (transparent PNG) at canvas scale.</summary>
public sealed record TextImage(string Path, int Width, int Height);

/// <summary>
/// Turns an <see cref="EditProject"/> into a single ffmpeg command.
/// </summary>
/// <remarks>
/// HOW: each main-track clip is its own ffmpeg input, opened with
/// <c>-ss/-t</c> on the input side so ffmpeg only decodes the frames the clip
/// uses (fast seeking, frame-accurate because the stream is re-encoded). Its
/// picture is sped up/slowed (or reversed, or frozen), fitted to the canvas,
/// forced to the canvas frame rate and padded/trimmed to EXACTLY its segment
/// length; its audio gets the same treatment. Equal-length video/audio pairs
/// keep sync across dozens of cuts; without the pad/trim, small decoder
/// rounding differences add up and audio drifts by the end.
///
/// TRANSITIONS: a transition of length D is centred on its cut, so each side
/// contributes D/2 of extra frames ("handles") beyond its in/out point.
/// Segment = head + Duration + tail. Runs of clips without transitions are
/// joined with one <c>concat</c>; runs are joined to each other with
/// <c>xfade</c>/<c>acrossfade</c> at offset cut − D/2. Because the running
/// stream then ends at cut + D/2 and the overlap is D, the total length stays
/// exactly the sum of clip durations. Missing handle frames (a clip that
/// already starts at frame 0) are made by holding the edge frame.
///
/// After the main picture: V2 overlays (each its own input, shifted to its
/// start and enabled only during its window), then the caption, then output
/// scaling. Lane audio is mixed onto the main audio with <c>amix</c>.
///
/// The filter graph is plain text, so tests can check it without running ffmpeg.
/// </remarks>
public static class TimelineRenderer
{
    private const int AudioRate = 48000;

    /// <summary>One main-track clip's segment: its handles (timeline time) around the clip.</summary>
    private readonly record struct Segment(long Head, long Tail)
    {
    }

    public static RenderPlan Build(EditProject project, RenderOptions options)
    {
        var timeline = project.Timeline;
        if (timeline.Clips.Count == 0)
            throw new InvalidOperationException("The timeline is empty.");
        var media = project.MediaById;
        var canvas = timeline.Canvas;
        var export = project.Export;
        var scaling = ScaleFlags(options.Preview ? ScalingQuality.Fastest : export.Scaling);

        var args = new List<string> { "-hide_banner", "-loglevel", "error", "-y", "-progress", "pipe:1", "-nostats" };
        var graph = new StringBuilder();

        // Transition lengths per cut: transitionAfter[i] is the one between clip i and i+1.
        var transitionAfter = new Transition?[timeline.Clips.Count];
        foreach (var transition in timeline.Transitions)
        {
            var index = TimelineLayout.IndexOf(timeline, transition.AfterClipId);
            if (index >= 0 && index + 1 < timeline.Clips.Count)
                transitionAfter[index] = transition;
        }

        for (var i = 0; i < timeline.Clips.Count; i++)
        {
            var clip = timeline.Clips[i];
            if (!media.TryGetValue(clip.MediaId, out var source))
                throw new InvalidOperationException($"A clip refers to media that's missing from the project ({clip.MediaId}).");
            var segment = new Segment(
                i > 0 && transitionAfter[i - 1] is { } before ? before.Duration / 2 : 0,
                transitionAfter[i] is { } after ? after.Duration - after.Duration / 2 : 0);
            AppendClip(args, graph, i, clip, source, segment, timeline, scaling, options.SoundOnly);
        }

        JoinMainTrack(graph, timeline, transitionAfter, options.SoundOnly);

        var inputIndex = timeline.Clips.Count;
        var encoder = options.Preview ? PreviewEncoder(options.VideoEncoder) : options.VideoEncoder;
        if (options.SoundOnly)
        {
            AppendMix(args, graph, ref inputIndex, project, options);
            args.AddRange(["-filter_complex", graph.ToString(), "-map", "[aout]", .. AudioEncoderArgs(options)]);
            return new RenderPlan(args, Ticks.ToSeconds(timeline.Duration), encoder);
        }

        // Final picture: overlays, caption, then export size/rate if they differ from the canvas.
        var picture = "vcat";
        if (!timeline.OverlaysHidden)
        {
            foreach (var overlay in timeline.Overlays.Where(o => o.Start < timeline.Duration))
            {
                if (!media.TryGetValue(overlay.MediaId, out var source))
                    throw new InvalidOperationException($"An overlay refers to media that's missing from the project ({overlay.MediaId}).");
                picture = AppendOverlay(args, graph, inputIndex++, overlay, source, picture, canvas, scaling);
            }
        }

        if (!timeline.TextsHidden)
        {
            // Lower tracks first, so T2 draws over T1.
            foreach (var text in timeline.Texts.Where(t => t.Start < timeline.Duration && t.Text.Trim().Length > 0).OrderBy(t => t.Track).ThenBy(t => t.Start))
                picture = AppendTextImage(args, graph, inputIndex++, text.Id, options, text.Start, text.Duration, text.X, text.Y,
                    text.Opacity, text.AnimateIn, text.AnimateOut, text.AnimationLength, picture, canvas, text);
        }
        if (!timeline.CaptionsHidden)
        {
            foreach (var cue in timeline.Captions.Where(c => c.Start < timeline.Duration && c.Text.Trim().Length > 0))
                picture = AppendTextImage(args, graph, inputIndex++, cue.Id, options, cue.Start, cue.Duration, 0.5, timeline.CaptionY,
                    1, ItemAnimation.None, ItemAnimation.None, 0, picture, canvas);
        }

        var (outWidth, outHeight, outFps) = OutputFormat(project, options);
        graph.Append(CultureInfo.InvariantCulture, $"[{picture}]").Append("null");
        graph.Append(CaptionFilter(timeline.Caption));
        if (outWidth != canvas.Width || outHeight != canvas.Height)
            graph.Append(CultureInfo.InvariantCulture, $",scale=w={outWidth}:h={outHeight}:force_original_aspect_ratio=decrease:flags={scaling},pad=w={outWidth}:h={outHeight}:x=(ow-iw)/2:y=(oh-ih)/2:color=black,setsar=1");
        if (Math.Abs(outFps - canvas.Fps) > 0.01)
            graph.Append(CultureInfo.InvariantCulture, $",fps={F(outFps)}");
        graph.Append(",format=yuv420p[vout];");

        AppendMix(args, graph, ref inputIndex, project, options);
        args.AddRange(["-filter_complex", graph.ToString(), "-map", "[vout]", "-map", "[aout]"]);
        args.AddRange(VideoEncoderArgs(encoder, options.Preview ? ExportQuality.Small : export.Quality, outFps));
        args.AddRange([.. AudioEncoderArgs(options), "-movflags", "+faststart"]);
        return new RenderPlan(args, Ticks.ToSeconds(timeline.Duration), encoder);
    }

    private static string[] AudioEncoderArgs(RenderOptions options) =>
        ["-c:a", "aac", "-b:a", options.Preview ? "128k" : "192k", "-ar", AudioRate.ToString(CultureInfo.InvariantCulture)];

    /// <summary>The clips' joined sound [acat] with the audio tracks on top, as [aout].</summary>
    private static void AppendMix(List<string> args, StringBuilder graph, ref int inputIndex, EditProject project, RenderOptions options)
    {
        var timeline = project.Timeline;
        var laneLabels = AppendLaneAudio(args, graph, ref inputIndex, timeline, project.MediaById);
        graph.Append("[acat]");
        if (laneLabels.Count > 0)
        {
            graph.Append(string.Concat(laneLabels.Select(l => $"[{l}]")))
                 .Append(CultureInfo.InvariantCulture, $"amix=inputs={laneLabels.Count + 1}:normalize=0:duration=first:dropout_transition=0,");
        }
        graph.Append(CultureInfo.InvariantCulture, $"volume={F(timeline.MasterGain)}");
        // Music on top of game sound can sum past full scale; a limiter (without
        // its auto-levelling) catches peaks instead of letting them clip.
        if (laneLabels.Count > 0)
            graph.Append(",alimiter=limit=0.95:level=0");
        if (project.Export.NormalizeLoudness && !options.Preview && !options.SoundOnly)
            graph.Append(CultureInfo.InvariantCulture, $",loudnorm=I=-14:TP=-1:LRA=11,aresample={AudioRate}");
        graph.Append("[aout]");
    }

    /// <summary>
    /// One main-track clip as [v{i}]/[a{i}], each exactly head + duration + tail long.
    /// </summary>
    private static void AppendClip(List<string> args, StringBuilder graph, int i, TimelineClip clip, MediaRef source,
        Segment segment, Timeline timeline, string scaling, bool soundOnly)
    {
        var canvas = timeline.Canvas;
        var segmentLength = segment.Head + clip.Duration + segment.Tail;
        var length = Seconds(segmentLength);
        var isVideo = source.Kind == MediaKind.Video;
        long headPad = 0; // timeline time at the start with no source frames (edge frame held)
        // Media time range the input delivers; its first frame has filter time 0.
        long readFrom = clip.SourceIn, readTo = clip.SourceIn + 1;

        if (!isVideo)
        {
            AddStillInput(args, source, segmentLength, canvas.Fps);
        }
        else if (clip.Hold)
        {
            // Decode a moment from the frozen frame on; only the first frame is used.
            args.AddRange(["-ss", Seconds(clip.SourceIn), "-t", "0.5", "-i", source.Path]);
        }
        else
        {
            // Handles in source time. Backward, the head (before the clip on the
            // timeline) comes from AFTER the source range, and the tail from before it.
            var wantBefore = (long)Math.Round((clip.Reverse ? segment.Tail : segment.Head) * clip.Speed);
            var wantAfter = (long)Math.Round((clip.Reverse ? segment.Head : segment.Tail) * clip.Speed);
            var gotBefore = Math.Min(wantBefore, clip.SourceIn);
            var gotAfter = source.Duration > 0 ? Math.Clamp(source.Duration - clip.SourceOut, 0, wantAfter) : wantAfter;
            var missingHead = clip.Reverse ? wantAfter - gotAfter : wantBefore - gotBefore;
            headPad = (long)Math.Round(missingHead / clip.Speed);
            readFrom = clip.SourceIn - gotBefore;
            readTo = clip.SourceOut + gotAfter;
            args.AddRange(["-ss", Seconds(readFrom), "-t", Seconds(readTo - readFrom), "-i", source.Path]);
        }

        graph.Append(AudioChain(i, timeline, clip, source, length, headPad, segment.Head)).Append(';');
        if (soundOnly)
            return;

        // Blurs come first: they're stored in the video's own time and picture, which only exist before the
        // speed, crop and zoom below.
        var picture = $"{i}:v";
        if (clip.Hold && isVideo && clip.Blurs.Count > 0)
        {
            // Only one frame is used, so only one is blurred.
            graph.Append(CultureInfo.InvariantCulture, $"[{picture}]trim=end_frame=1,setpts=PTS-STARTPTS[h{i}];");
            picture = $"h{i}";
        }
        picture = BlurFilters.Append(graph, picture, clip, source, readFrom, readTo, $"c{i}");
        graph.Append(CultureInfo.InvariantCulture, $"[{picture}]");
        if (clip.Hold && isVideo)
            graph.Append("trim=end_frame=1,setpts=PTS-STARTPTS,");
        else if (isVideo)
            graph.Append(CultureInfo.InvariantCulture, $"setpts=(PTS-STARTPTS)/{F(clip.Speed)},").Append(clip.Reverse ? "reverse," : "");
        else
            graph.Append("setpts=PTS-STARTPTS,");
        graph.Append(CultureInfo.InvariantCulture, $"fps={F(canvas.Fps)},");
        if (clip.HasAnimatedMotion())
            graph.Append(FitFilter(timeline.Fill, Motion.Default, canvas, scaling, $"c{i}"))
                 .Append(',').Append(AnimatedMotion(clip, canvas, segment.Head));
        else
            graph.Append(FitFilter(timeline.Fill, clip.Motion, canvas, scaling, $"c{i}"));
        if (clip.Color is { IsNeutral: false } look)
            graph.Append(ColorFilter(look));
        graph.Append(timeline.VideoHidden ? ",drawbox=color=black:t=fill" : "");
        graph.Append(",format=yuv420p,setsar=1");
        // Hold the first frame for missing head frames and the last one for the
        // tail/rounding, then cut to the exact segment length. The final fps=
        // matters: setpts leaves the frame rate unknown, and xfade refuses
        // inputs without a constant one.
        var startPad = headPad > 0 ? $"start_mode=clone:start_duration={Seconds(headPad)}:" : "";
        var stopPad = Seconds(segment.Tail + (clip.Hold ? clip.Duration : 0) + 2 * Ticks.PerSecond);
        graph.Append(CultureInfo.InvariantCulture, $",tpad={startPad}stop_mode=clone:stop_duration={stopPad},trim=duration={length},setpts=PTS-STARTPTS,fps={F(canvas.Fps)}[v{i}];");
    }

    /// <summary>
    /// Joins [v0..]/[a0..] into [vcat]/[acat]: concat inside runs without
    /// transitions, xfade/acrossfade between runs (see class remarks).
    /// </summary>
    private static void JoinMainTrack(StringBuilder graph, Timeline timeline, Transition?[] transitionAfter, bool soundOnly)
    {
        var count = timeline.Clips.Count;
        var runs = new List<(int First, int Last)>();
        var runStart = 0;
        for (var i = 0; i < count; i++)
        {
            if (transitionAfter[i] is not null || i == count - 1)
            {
                runs.Add((runStart, i));
                runStart = i + 1;
            }
        }

        string Run(int r)
        {
            var (first, last) = runs[r];
            if (first == last)
                return $"{first}";
            var label = $"run{r}";
            if (soundOnly)
            {
                for (var i = first; i <= last; i++)
                    graph.Append(CultureInfo.InvariantCulture, $"[a{i}]");
                graph.Append(CultureInfo.InvariantCulture, $"concat=n={last - first + 1}:v=0:a=1[a{label}];");
                return label;
            }
            for (var i = first; i <= last; i++)
                graph.Append(CultureInfo.InvariantCulture, $"[v{i}][a{i}]");
            // concat outputs a microsecond time base; xfade needs both inputs on the same one.
            graph.Append(CultureInfo.InvariantCulture, $"concat=n={last - first + 1}:v=1:a=1[v{label}c][a{label}];[v{label}c]fps={F(timeline.Canvas.Fps)}[v{label}];");
            return label;
        }

        var accumulated = Run(0);
        for (var r = 1; r < runs.Count; r++)
        {
            var next = Run(r);
            var transition = transitionAfter[runs[r - 1].Last]!;
            var cut = TimelineLayout.StartOf(timeline, runs[r].First);
            var offset = Seconds(cut - transition.Duration / 2);
            var d = Seconds(transition.Duration);
            var label = $"x{r}";
            if (!soundOnly)
                graph.Append(CultureInfo.InvariantCulture,
                    $"[v{accumulated}][v{next}]xfade=transition={Transitions.XfadeName(transition.Kind)}:duration={d}:offset={offset}[v{label}];");
            graph.Append(CultureInfo.InvariantCulture, $"[a{accumulated}][a{next}]acrossfade=d={d}[a{label}];");
            accumulated = label;
        }
        if (!soundOnly)
            graph.Append(CultureInfo.InvariantCulture, $"[v{accumulated}]null[vcat];");
        graph.Append(CultureInfo.InvariantCulture, $"[a{accumulated}]anull[acat];");
    }

    /// <summary>
    /// Keyframed zoom/pan of a clip, applied to the already-fitted canvas-size picture.
    /// </summary>
    /// <remarks>
    /// zoompan crops a window of iw/zoom and scales it to the output; its window
    /// position is whole pixels, which makes slow moves judder. Doubling the
    /// picture first halves that step. Time comes from the output frame number
    /// (<c>on</c>), minus the head handle, so keyframe times are clip-relative.
    /// Properties without keys use the clip's fixed <see cref="Motion"/>.
    /// </remarks>
    public static string AnimatedMotion(TimelineClip clip, CanvasSettings canvas, long head)
    {
        // Plain commas: these expressions are inside single quotes, which protect them in the graph.
        var time = $"(on/{F(canvas.Fps)}-{Seconds(head)})";
        string Value(AnimatedProperty property, Func<double, double> map) =>
            clip.Keyframes?.Track(property) is { Keys.Count: > 0 } track
                ? Keyframes.Expression(track, time, map)
                : F(map(clip.BaseValue(property)));
        var zoom = Value(AnimatedProperty.Zoom, v => Math.Clamp(v, 1, 8));
        var panX = Value(AnimatedProperty.PanX, v => 0.5 + Math.Clamp(v, -1, 1) / 2);
        var panY = Value(AnimatedProperty.PanY, v => 0.5 + Math.Clamp(v, -1, 1) / 2);
        return $"scale=w={canvas.Width * 2}:h={canvas.Height * 2}:flags=bicubic," +
               $"zoompan=z='{zoom}':x='(iw-iw/zoom)*({panX})':y='(ih-ih/zoom)*({panY})'" +
               $":d=1:s={canvas.Width}x{canvas.Height}:fps={F(canvas.Fps)}";
    }

    /// <summary>A picture over the main track; returns the label of the picture with it composited.</summary>
    private static string AppendOverlay(List<string> args, StringBuilder graph, int input, OverlayClip overlay, MediaRef source,
        string under, CanvasSettings canvas, string scaling)
    {
        switch (source.Kind)
        {
            case MediaKind.Image:
            case MediaKind.Gif:
                AddStillInput(args, source, overlay.Duration, canvas.Fps);
                break;
            default:
                args.AddRange(["-ss", Seconds(overlay.SourceIn), "-t", Seconds(overlay.Duration), "-i", source.Path]);
                break;
        }
        var r = overlay.Rect.ClampedToFrame();
        var boxW = ExportPresets.Even((int)Math.Round(r.Width * canvas.Width));
        var boxH = ExportPresets.Even((int)Math.Round(r.Height * canvas.Height));
        var x = (int)Math.Round(r.X * canvas.Width);
        var y = (int)Math.Round(r.Y * canvas.Height);
        var start = Seconds(overlay.Start);
        var end = Seconds(overlay.End);
        var label = $"ov{input}";
        graph.Append(CultureInfo.InvariantCulture,
            $"[{input}:v]fps={F(canvas.Fps)},scale=w={Math.Max(2, boxW)}:h={Math.Max(2, boxH)}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags={scaling},format=yuva420p");
        if (overlay.ChromaKey is { } key)
            graph.Append(CultureInfo.InvariantCulture,
                $",chromakey=color=0x{SafeHex(key.Color)}:similarity={F(Math.Clamp(key.Similarity, 0.01, 1))}:blend={F(Math.Clamp(key.Blend, 0, 1))}");
        graph.Append(CultureInfo.InvariantCulture, $",setpts=PTS-STARTPTS+{start}/TB");
        graph.Append(AlphaFades(overlay.Start, overlay.Duration, overlay.AnimateIn, overlay.AnimateOut, overlay.AnimationLength));
        graph.Append(ItemTransforms(overlay, overlay.Start));
        graph.Append(CultureInfo.InvariantCulture, $"[{label}s];");
        // Centred on its box's centre (plus any slide); only drawn during its window
        // (eof_action=pass: nothing after it ends). Keyed X/Y move the box's corner.
        var (slideX, slideY) = SlideExpressions(overlay.Start, overlay.Duration, overlay.AnimateIn, overlay.AnimateOut, overlay.AnimationLength, canvas);
        var local = $"(t-{start})";
        var left = PositionExpression(overlay, AnimatedProperty.X, local, canvas.Width, x);
        var top = PositionExpression(overlay, AnimatedProperty.Y, local, canvas.Height, y);
        graph.Append(CultureInfo.InvariantCulture,
            $"[{under}][{label}s]overlay=x='{left}+{boxW}/2-w/2{slideX}':y='{top}+{boxH}/2-h/2{slideY}':enable='between(t,{start},{end})':eof_action=pass[{label}];");
        return label;
    }

    /// <summary>
    /// A pre-rendered text picture centred on (<paramref name="cx"/>, <paramref name="cy"/>)
    /// (fractions of the frame), with the same opacity/animation rules as overlays.
    /// </summary>
    private static string AppendTextImage(List<string> args, StringBuilder graph, int input, string id, RenderOptions options,
        long startTicks, long duration, double cx, double cy, double opacity, ItemAnimation animateIn, ItemAnimation animateOut,
        long animationLength, string under, CanvasSettings canvas, TextClip? animated = null)
    {
        if (!options.TextImages.TryGetValue(id, out var image))
            throw new InvalidOperationException($"The text picture for {id} wasn't prepared.");
        args.AddRange(["-loop", "1", "-framerate", F(canvas.Fps), "-t", Seconds(duration), "-i", image.Path]);
        var start = Seconds(startTicks);
        var end = Seconds(startTicks + duration);
        var label = $"tx{input}";
        graph.Append(CultureInfo.InvariantCulture, $"[{input}:v]format=yuva420p");
        if (animated is null && opacity < 1)
            graph.Append(CultureInfo.InvariantCulture, $",colorchannelmixer=aa={F(Math.Clamp(opacity, 0, 1))}");
        graph.Append(CultureInfo.InvariantCulture, $",setpts=PTS-STARTPTS+{start}/TB");
        graph.Append(AlphaFades(startTicks, duration, animateIn, animateOut, animationLength));
        if (animated is not null)
            graph.Append(ItemTransforms(animated, startTicks));
        graph.Append(CultureInfo.InvariantCulture, $"[{label}s];");
        var x = (int)Math.Round(cx * canvas.Width);
        var y = (int)Math.Round(cy * canvas.Height);
        var local = $"(t-{start})";
        var left = animated is null ? $"{x}" : PositionExpression(animated, AnimatedProperty.X, local, canvas.Width, x);
        var top = animated is null ? $"{y}" : PositionExpression(animated, AnimatedProperty.Y, local, canvas.Height, y);
        var (slideX, slideY) = SlideExpressions(startTicks, duration, animateIn, animateOut, animationLength, canvas);
        graph.Append(CultureInfo.InvariantCulture,
            $"[{under}][{label}s]overlay=x='{left}-w/2{slideX}':y='{top}-h/2{slideY}':enable='between(t,{start},{end})':eof_action=pass[{label}];");
        return label;
    }

    /// <summary>
    /// Opacity, rotation and size of a free-placed picture item (fixed or
    /// keyframed), as filters after its <c>setpts</c> (so time is timeline time).
    /// </summary>
    /// <remarks>
    /// ORDER MATTERS. geq (keyed opacity) and rotate are configured for one frame
    /// size, so they run before the keyed scale, which changes the size every
    /// frame; overlay copes with that because its x/y re-centre on w/h. Rotation
    /// draws into a square as big as the diagonal (transparent corners) so no
    /// angle crops the picture. A fixed opacity uses the cheap channel mixer;
    /// only keyed opacity pays for geq's per-pixel expression.
    /// </remarks>
    private static string ItemTransforms(IAnimatedItem item, long startTicks)
    {
        var local = $"(t-{Seconds(startTicks)})";
        var result = new StringBuilder();
        if (item.Keyframes?.Track(AnimatedProperty.Opacity) is { Keys.Count: > 0 } opacity)
        {
            // geq names time T, not t.
            var alpha = Keyframes.Expression(opacity, $"(T-{Seconds(startTicks)})", v => Math.Clamp(v, 0, 1));
            result.Append(CultureInfo.InvariantCulture, $",geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)':a='alpha(X,Y)*({alpha})'");
        }
        else if (item.BaseValue(AnimatedProperty.Opacity) < 1)
        {
            result.Append(CultureInfo.InvariantCulture, $",colorchannelmixer=aa={F(Math.Clamp(item.BaseValue(AnimatedProperty.Opacity), 0, 1))}");
        }

        var rotation = item.Keyframes?.Track(AnimatedProperty.Rotation) is { Keys.Count: > 0 } turn
            ? Keyframes.Expression(turn, local)
            : Math.Abs(item.BaseValue(AnimatedProperty.Rotation)) > 0.01 ? F(item.BaseValue(AnimatedProperty.Rotation)) : null;
        if (rotation is not null)
        {
            const string side = "ceil(hypot(iw,ih)/2)*2";
            result.Append(CultureInfo.InvariantCulture, $",rotate=a='({rotation})*PI/180':ow='{side}':oh='{side}':c=none");
        }

        if (item.Keyframes?.Track(AnimatedProperty.Scale) is { Keys.Count: > 0 } scale)
        {
            var factor = Keyframes.Expression(scale, local, v => Math.Clamp(v, 0.05, 8));
            result.Append(CultureInfo.InvariantCulture,
                $",scale=w='max(2,trunc(iw*({factor})/2)*2)':h='max(2,trunc(ih*({factor})/2)*2)':eval=frame");
        }
        return result.ToString();
    }

    /// <summary>A keyed X/Y as a pixel expression of the overlay filter's time, or the fixed pixel position.</summary>
    private static string PositionExpression(IAnimatedItem item, AnimatedProperty property, string localTime, int frameSize, int fixedPixels) =>
        item.Keyframes?.Track(property) is { Keys.Count: > 0 } track
            ? $"({Keyframes.Expression(track, localTime, v => Math.Clamp(v, -1, 2) * frameSize)})"
            : $"{fixedPixels}";

    /// <summary>Linear alpha fades for the in/out animations (every animation fades; see <see cref="ItemMotion"/>).</summary>
    private static string AlphaFades(long start, long duration, ItemAnimation animateIn, ItemAnimation animateOut, long length)
    {
        if (length <= 0)
            return "";
        var len = Math.Min(length, duration / 2);
        var result = new StringBuilder();
        if (animateIn != ItemAnimation.None)
            result.Append(CultureInfo.InvariantCulture, $",fade=t=in:st={Seconds(start)}:d={Seconds(len)}:alpha=1");
        if (animateOut != ItemAnimation.None)
            result.Append(CultureInfo.InvariantCulture, $",fade=t=out:st={Seconds(start + duration - len)}:d={Seconds(len)}:alpha=1");
        return result.ToString();
    }

    /// <summary>
    /// Extra x/y terms (each starting with "+", or empty) for slides, mirroring
    /// <see cref="ItemMotion.At"/>: offset × (1 − smoothstep(p)). Plain commas: the
    /// expressions sit inside single quotes in the graph.
    /// </summary>
    internal static (string X, string Y) SlideExpressions(long start, long duration, ItemAnimation animateIn, ItemAnimation animateOut, long length, CanvasSettings canvas)
    {
        if (length <= 0)
            return ("", "");
        var len = Ticks.ToSeconds(Math.Min(length, duration / 2));
        var s = Ticks.ToSeconds(start);
        var e = Ticks.ToSeconds(start + duration);
        string x = "", y = "";
        void Add(ItemAnimation animation, bool inbound)
        {
            var (ox, oy) = ItemMotion.Offset(animation, inbound);
            if (ox == 0 && oy == 0)
                return;
            var p = inbound ? $"clip((t-{F(s)})/{F(len)},0,1)" : $"clip(({F(e)}-t)/{F(len)},0,1)";
            var remaining = $"(1-{p}*{p}*(3-2*{p}))";
            if (ox != 0)
                x += $"+{F(ox * canvas.Width)}*{remaining}";
            if (oy != 0)
                y += $"+{F(oy * canvas.Height)}*{remaining}";
        }
        Add(animateIn, inbound: true);
        Add(animateOut, inbound: false);
        return (x, y);
    }

    /// <summary>
    /// The color formula of <see cref="ColorAdjust"/> as filters: one channel mixer
    /// (saturation × temperature) then a per-channel curve (contrast, brightness),
    /// in full-range planar RGB.
    /// </summary>
    public static string ColorFilter(ColorAdjust look)
    {
        var m = look.Matrix();
        var c = F(look.Contrast);
        var b = F(look.Brightness * 255);
        var curve = $"clip((val-127.5)*{c}+127.5+{b},0,255)";
        return string.Create(CultureInfo.InvariantCulture,
            $",format=gbrp,colorchannelmixer=rr={F(m[0])}:rg={F(m[1])}:rb={F(m[2])}:gr={F(m[3])}:gg={F(m[4])}:gb={F(m[5])}:br={F(m[6])}:bg={F(m[7])}:bb={F(m[8])}" +
            $",lutrgb=r='{curve}':g='{curve}':b='{curve}'");
    }

    private static string SafeHex(string color)
    {
        var hex = new string((color ?? "").Where(Uri.IsHexDigit).ToArray());
        return hex.Length == 6 ? hex.ToUpperInvariant() : "00FF00";
    }

    /// <summary>
    /// Lane audio clips as delayed, faded streams for amix. Muted lanes are left
    /// out (solo is a preview-only listening aid). Returns the labels added.
    /// </summary>
    private static List<string> AppendLaneAudio(List<string> args, StringBuilder graph, ref int input, Timeline timeline, IReadOnlyDictionary<string, MediaRef> media)
    {
        var labels = new List<string>();
        foreach (var lane in timeline.AudioLanes.Where(l => !l.Muted && l.Gain > 0))
        {
            foreach (var audio in lane.Clips.Where(c => c.Start < timeline.Duration && (c.Volume > 0 || c.IsAnimated(AnimatedProperty.Volume))))
            {
                if (!media.TryGetValue(audio.MediaId, out var source))
                    throw new InvalidOperationException($"An audio clip refers to media that's missing from the project ({audio.MediaId}).");
                args.AddRange(["-ss", Seconds(audio.SourceIn), "-t", Seconds(audio.Duration), "-i", source.Path]);
                var label = $"l{input}";
                var chain = new StringBuilder();
                chain.Append(CultureInfo.InvariantCulture,
                    $"[{input}:a:{audio.SourceTrack}]aresample={AudioRate},aformat=sample_fmts=fltp:channel_layouts=stereo,asetpts=PTS-STARTPTS,");
                // asetpts made t clip-relative, which is what keyframe times are.
                chain.Append(audio.Keyframes?.Track(AnimatedProperty.Volume) is { Keys.Count: > 0 } level
                    ? $"volume='{F(lane.Gain)}*({Keyframes.Expression(level, "t", v => Math.Clamp(v, 0, 4))})':eval=frame"
                    : $"volume={F(audio.Volume * lane.Gain)}");
                if (audio.FadeIn > 0)
                    chain.Append(CultureInfo.InvariantCulture, $",afade=t=in:st=0:d={Seconds(audio.FadeIn)}");
                if (audio.FadeOut > 0)
                    chain.Append(CultureInfo.InvariantCulture, $",afade=t=out:st={Seconds(Math.Max(0, audio.Duration - audio.FadeOut))}:d={Seconds(audio.FadeOut)}");
                var delayMs = (long)Math.Round(audio.Start / 1000.0);
                if (delayMs > 0)
                    chain.Append(CultureInfo.InvariantCulture, $",adelay={delayMs}:all=1");
                graph.Append(chain).Append(CultureInfo.InvariantCulture, $"[{label}];");
                labels.Add(label);
                input++;
            }
        }
        return labels;
    }

    /// <summary>Width, height and fps of the file that will be written.</summary>
    public static (int Width, int Height, double Fps) OutputFormat(EditProject project, RenderOptions options)
    {
        var canvas = project.Timeline.Canvas;
        var export = project.Export;
        var width = export.Width > 0 ? export.Width : canvas.Width;
        var height = export.Height > 0 ? export.Height : canvas.Height;
        var fps = export.Fps > 0 ? export.Fps : canvas.Fps;
        if (options.Preview)
        {
            // Keep the canvas shape, at a small width, for a fast render.
            width = Math.Min(options.PreviewWidth, canvas.Width);
            height = (int)Math.Round(width * canvas.Height / (double)canvas.Width);
            fps = Math.Min(30, canvas.Fps);
        }
        return (ExportPresets.Even(width), ExportPresets.Even(height), fps);
    }

    private static void AddStillInput(List<string> args, MediaRef source, long length, double fps)
    {
        var seconds = Seconds(length);
        if (source.Kind == MediaKind.Gif)
            // Loop the animation for as long as it's on screen.
            args.AddRange(["-ignore_loop", "0", "-t", seconds, "-i", source.Path]);
        else
            // A still repeated at the canvas rate.
            args.AddRange(["-loop", "1", "-framerate", F(fps), "-t", seconds, "-i", source.Path]);
    }

    /// <summary>
    /// Picture placement for one clip. <paramref name="label"/> keeps the
    /// intermediate pad names unique in the graph.
    /// </summary>
    public static string FitFilter(FrameFill fill, Motion motion, CanvasSettings canvas, string scaling, string label)
    {
        var zoom = Math.Clamp(motion.Zoom, 1, 8);
        var w = canvas.Width;
        var h = canvas.Height;
        var zw = ExportPresets.Even((int)Math.Ceiling(w * zoom));
        var zh = ExportPresets.Even((int)Math.Ceiling(h * zoom));
        // Pan -1..1 maps to the crop window's left/top edge 0..(spare room).
        var px = F(0.5 + Math.Clamp(motion.PanX, -1, 1) / 2);
        var py = F(0.5 + Math.Clamp(motion.PanY, -1, 1) / 2);
        var cropToCanvas = $"crop={w}:{h}:(iw-{w})*{px}:(ih-{h})*{py}";

        switch (fill)
        {
            case FrameFill.Fit:
                // Bars only where the zoomed picture is smaller than the canvas.
                return $"scale=w={zw}:h={zh}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags={scaling}," +
                       $"pad=w=max(iw\\,{w}):h=max(ih\\,{h}):x=(ow-iw)/2:y=(oh-ih)/2:color=black,{cropToCanvas}";
            case FrameFill.Blur:
                // Blurred, zoomed copy fills the frame; the sharp picture sits on top.
                return $"split=2[{label}bg][{label}fg];" +
                       $"[{label}bg]scale=w={w}:h={h}:force_original_aspect_ratio=increase:flags=fast_bilinear,crop={w}:{h},boxblur=20:2[{label}bb];" +
                       $"[{label}fg]scale=w={zw}:h={zh}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags={scaling}," +
                       $"crop=w=min(iw\\,{w}):h=min(ih\\,{h}):x=(iw-min(iw\\,{w}))*{px}:y=(ih-min(ih\\,{h}))*{py}[{label}ff];" +
                       $"[{label}bb][{label}ff]overlay=x=(W-w)/2:y=(H-h)/2";
            default:
                return $"scale=w={zw}:h={zh}:force_original_aspect_ratio=increase:flags={scaling},{cropToCanvas}";
        }
    }

    /// <summary>
    /// One clip's audio, as exactly <paramref name="duration"/> seconds of
    /// 48 kHz stereo: the file's mix, or its separate tracks added up again (see <see cref="SoundTracks.Heard"/>).
    /// </summary>
    private static string AudioChain(int index, Timeline timeline, TimelineClip clip, MediaRef source, string duration, long headPad, long head)
    {
        // Backward clips play their sound backward too; missing head frames get silence.
        var reverse = clip.Reverse ? "areverse," : "";
        var delay = headPad > 0 ? $"adelay={(long)Math.Round(headPad / 1000.0)}:all=1," : "";
        // Keyed volume goes last, where t is segment time: clip time + the head handle.
        var animated = clip.Keyframes?.Track(AnimatedProperty.Volume) is { Keys.Count: > 0 } level
            ? $",volume='{Keyframes.Expression(level, $"(t-{Seconds(head)})", v => Math.Clamp(v, 0, 4))}':eval=frame"
            : "";
        var tracks = clip.Volume <= 0 && animated.Length == 0 ? [] : SoundTracks.Heard(timeline, clip, source);
        if (tracks.Count == 0)
            return $"anullsrc=r={AudioRate}:cl=stereo,atrim=duration={duration},asetpts=PTS-STARTPTS[a{index}]";

        var volume = animated.Length > 0 ? "" : $"volume={F(clip.Volume)},";
        // Every track is cut to the exact length and only then faded, because fades are in timeline time.
        string Track(HeardTrack track, string output)
        {
            var gain = Math.Abs(track.Gain - 1) < 1e-9 ? "" : $"volume={F(track.Gain)},";
            return $"[{index}:a:{track.Index}]{Atempo(clip.Speed)}{gain}{volume}aresample={AudioRate},aformat=sample_fmts=fltp:channel_layouts=stereo," +
                   $"{reverse}{delay}apad,atrim=duration={duration},asetpts=PTS-STARTPTS{Fade(track.Fade, head, clip.Duration)}{output}";
        }
        if (tracks.Count == 1)
            return Track(tracks[0], $"{animated}[a{index}]");
        // Levels above 100% can push the sum past full scale, so a limiter catches the peaks.
        return string.Concat(tracks.Select(t => Track(t, $"[t{index}_{t.Index}];"))) +
               string.Concat(tracks.Select(t => $"[t{index}_{t.Index}]")) +
               $"amix=inputs={tracks.Count}:normalize=0,alimiter=limit=0.95:level=0{animated}[a{index}]";
    }

    /// <summary>Fade filters for a clip that starts <paramref name="head"/> into its segment.</summary>
    private static string Fade(TrackFade fade, long head, long duration)
    {
        var fadeIn = Math.Min(fade.In, duration);
        var fadeOut = Math.Min(fade.Out, duration);
        return (fadeIn > 0 ? $",afade=t=in:st={Seconds(head)}:d={Seconds(fadeIn)}" : "") +
               (fadeOut > 0 ? $",afade=t=out:st={Seconds(head + duration - fadeOut)}:d={Seconds(fadeOut)}" : "");
    }

    /// <summary>atempo accepts 0.5..2 per instance; chain instances for 0.25..4.</summary>
    public static string Atempo(double speed)
    {
        if (Math.Abs(speed - 1) < 1e-9)
            return "";
        var parts = new List<string>();
        var remaining = speed;
        while (remaining > 2.0 + 1e-9)
        {
            parts.Add("atempo=2");
            remaining /= 2;
        }
        while (remaining < 0.5 - 1e-9)
        {
            parts.Add("atempo=0.5");
            remaining /= 0.5;
        }
        parts.Add($"atempo={F(remaining)}");
        return string.Join(",", parts) + ",";
    }

    public static IReadOnlyList<string> VideoEncoderArgs(string encoder, ExportQuality quality, double fps)
    {
        var level = quality switch { ExportQuality.Original => 0, ExportQuality.High => 1, ExportQuality.Medium => 2, _ => 3 };
        var gop = ((int)Math.Round(fps * 2)).ToString(CultureInfo.InvariantCulture);
        var common = new List<string> { "-c:v", encoder, "-g", gop, "-pix_fmt", "yuv420p" };
        switch (encoder)
        {
            case "libx264":
                common.AddRange(["-preset", level <= 1 ? "medium" : "fast", "-crf", Q(level, "16", "18", "22", "27")]);
                break;
            case "libx265":
                common.AddRange(["-preset", "fast", "-crf", Q(level, "20", "22", "26", "30"), "-tag:v", "hvc1"]);
                break;
            case "h264_nvenc":
            case "hevc_nvenc":
                common.AddRange(["-preset", "p5", "-rc", "vbr", "-cq", Q(level, "16", "19", "24", "29"), "-b:v", "0"]);
                break;
            case "h264_amf":
            case "hevc_amf":
                common.AddRange(["-quality", level <= 1 ? "quality" : "balanced", "-rc", "cqp",
                    "-qp_i", Q(level, "16", "18", "23", "28"), "-qp_p", Q(level, "18", "20", "25", "30")]);
                break;
            case "h264_qsv":
            case "hevc_qsv":
                common.AddRange(["-preset", "medium", "-global_quality", Q(level, "17", "20", "25", "30")]);
                break;
        }
        if (encoder.StartsWith("hevc_", StringComparison.Ordinal))
            common.AddRange(["-tag:v", "hvc1"]);
        return common;
    }

    private static string Q(int level, string original, string high, string medium, string small) =>
        level switch { 0 => original, 1 => high, 2 => medium, _ => small };

    private static string PreviewEncoder(string exportEncoder) =>
        exportEncoder.StartsWith("h264_", StringComparison.Ordinal) ? exportEncoder : "libx264";

    public static string ScaleFlags(ScalingQuality quality) => quality switch
    {
        ScalingQuality.Fastest => "fast_bilinear",
        ScalingQuality.Balanced => "bicubic",
        _ => "lanczos",
    };

    /// <summary>Text across the top of the whole edit; drawtext needs \, :, ' and % escaped.</summary>
    public static string CaptionFilter(string caption)
    {
        if (string.IsNullOrWhiteSpace(caption))
            return "";
        var text = caption.Trim()
            .Replace("\\", "\\\\\\\\")
            .Replace(":", "\\:")
            .Replace("'", "’")
            .Replace("%", "\\%");
        return $",drawtext=font='Segoe UI':text='{text}':fontcolor=white:fontsize=h/18:borderw=3:bordercolor=black@0.8:x=(w-text_w)/2:y=h*0.08";
    }

    private static string Seconds(long ticks) => Ticks.ToSeconds(ticks).ToString("0.######", CultureInfo.InvariantCulture);

    private static string F(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
