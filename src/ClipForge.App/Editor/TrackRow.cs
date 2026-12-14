using System;
using System.Collections.Generic;
using System.Linq;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

public enum TrackKind { Captions, Text, Overlay, Blur, Video, Divider, Audio, Lane }

/// <summary>The part of the timeline one blur covers.</summary>
public readonly record struct BlurBar(string Id, long Start, long End);

/// <summary>
/// One horizontal row of the timeline. The drawn timeline and the XAML track
/// headers both lay themselves out from the same list, so they can't drift apart.
/// </summary>
/// <param name="Key">Stable id: "V2", "B1", "V1", "A1", "S:mic" for one of the clips' sounds, or the lane id.</param>
/// <param name="Top">Distance from the top of the timeline control (the ruler is above the first row).</param>
public sealed record TrackRow(string Key, TrackKind Kind, string Label, string Name, double Top, double Height, AudioLane? Lane = null)
{
    public bool Locked { get; init; }
    public bool Hidden { get; init; }
    public bool Muted { get; init; }
    public bool Solo { get; init; }
    public double Bottom => Top + Height;
    public bool IsLane => Kind == TrackKind.Lane;
    /// <summary>Picture rows: they get the eye (hide) toggle.</summary>
    public bool IsVideo => Kind is TrackKind.Video or TrackKind.Overlay or TrackKind.Text or TrackKind.Captions;
    /// <summary>Rows of free-placed items (drawn on the lane background, shaded past the end).</summary>
    public bool IsFree => Kind is TrackKind.Lane or TrackKind.Overlay or TrackKind.Blur or TrackKind.Text or TrackKind.Captions;
    /// <summary>What lies on a blur row.</summary>
    public IReadOnlyList<BlurBar> Blurs { get; init; } = [];
    /// <summary>Which of the clips' separate sounds an audio row shows; null for all of it on one row.</summary>
    public string? SoundRole { get; init; }
    /// <summary>Text track number (0 = T1) for T rows, else -1.</summary>
    public int TextTrack => Kind == TrackKind.Text && int.TryParse(Key.AsSpan(1), out var n) ? n - 1 : -1;
    public bool IsSound => Kind is TrackKind.Audio or TrackKind.Lane;
    public bool IsDivider => Kind == TrackKind.Divider;
    public bool IsVoiceover => Lane?.Kind == AudioLaneKind.Voiceover;
    public bool CanRemove => Lane is { Clips.Count: 0 };
}

/// <summary>Row heights and order: ruler, render bar, V2 overlays, blurs, V1, divider, A1 clip audio, then the lanes.</summary>
public static class TrackLayout
{
    public const double RulerHeight = 34;
    /// <summary>Strip under the ruler: yellow where a render is needed to see the result, green where one is cached.</summary>
    public const double RenderBarHeight = 5;
    public const double HeaderHeight = RulerHeight + RenderBarHeight;
    public const double OverlayHeight = 40;
    public const double VideoHeight = 60;
    public const double DividerHeight = 6;
    public const double AudioHeight = 56;
    public const double LaneHeight = 48;
    /// <summary>A bit lower than the single row, because there are several.</summary>
    public const double SoundHeight = 44;
    public const double TextHeight = 40;
    public const double CaptionHeight = 40;
    public const double BlurHeight = 30;
    /// <summary>More blurs than this at the same moment share the last row, or they'd push the video out of view.</summary>
    private const int MaxBlurRows = 4;

    /// <param name="sounds">The clips' separate sounds, each on a row of its own. Null: one row for all of it.</param>
    public static IReadOnlyList<TrackRow> Rows(Timeline timeline, IReadOnlyList<SoundTrack>? sounds = null)
    {
        var rows = new List<TrackRow>();
        var top = HeaderHeight;
        void Add(TrackRow row)
        {
            rows.Add(row);
            top += row.Height;
        }
        // Captions and text tracks only appear once they have something on them.
        if (timeline.Captions.Count > 0)
            Add(new TrackRow("CC", TrackKind.Captions, "CC", "Captions", top, CaptionHeight) { Locked = timeline.CaptionsLocked, Hidden = timeline.CaptionsHidden });
        var textTracks = timeline.Texts.Count == 0 ? 0 : timeline.Texts.Max(t => t.Track) + 1;
        for (var track = textTracks - 1; track >= 0; track--)
            Add(new TrackRow($"T{track + 1}", TrackKind.Text, $"T{track + 1}", "Text", top, TextHeight) { Locked = timeline.TextsLocked, Hidden = timeline.TextsHidden });
        Add(new TrackRow("V2", TrackKind.Overlay, "V2", "Overlays", top, OverlayHeight) { Locked = timeline.OverlaysLocked, Hidden = timeline.OverlaysHidden });
        var number = 1;
        foreach (var bars in BlurRows(timeline))
            Add(new TrackRow($"B{number}", TrackKind.Blur, $"B{number++}", "Blur", top, BlurHeight) { Locked = timeline.VideoLocked, Blurs = bars });
        Add(new TrackRow("V1", TrackKind.Video, "V1", "Video", top, VideoHeight) { Locked = timeline.VideoLocked, Hidden = timeline.VideoHidden });
        Add(new TrackRow("divider", TrackKind.Divider, "", "", top, DividerHeight));
        number = 1;
        if (sounds is null)
        {
            Add(new TrackRow("A1", TrackKind.Audio, $"A{number++}", "Clip audio", top, AudioHeight)
            {
                Locked = timeline.AudioLocked, Muted = timeline.AudioMuted, Solo = timeline.AudioSolo,
            });
        }
        foreach (var sound in sounds ?? [])
        {
            var state = SoundTracks.Row(timeline, sound.Role);
            Add(new TrackRow("S:" + sound.Role, TrackKind.Audio, $"A{number++}", sound.Name, top, SoundHeight)
            {
                SoundRole = sound.Role,
                Locked = state.Locked || timeline.AudioLocked, Muted = state.Muted || timeline.AudioMuted, Solo = state.Solo || timeline.AudioSolo,
            });
        }
        foreach (var lane in timeline.AudioLanes)
        {
            Add(new TrackRow(lane.Id, TrackKind.Lane, $"A{number++}", lane.Name, top, LaneHeight, lane)
            {
                Locked = lane.Locked, Muted = lane.Muted, Solo = lane.Solo,
            });
        }
        return rows;
    }

    /// <summary>Puts every blur on the first row where it doesn't cover another one.</summary>
    private static List<List<BlurBar>> BlurRows(Timeline timeline)
    {
        var rows = new List<List<BlurBar>>();
        for (var i = 0; i < timeline.Clips.Count; i++)
        {
            foreach (var blur in timeline.Clips[i].Blurs)
            {
                if (Blurs.Window(timeline, i, blur, null) is not var (start, end))
                    continue; // the part it covers is trimmed off
                var bar = new BlurBar(blur.Id, start, end);
                var row = rows.FirstOrDefault(r => r.All(b => b.End <= start || b.Start >= end));
                if (row is null && rows.Count < MaxBlurRows)
                    rows.Add(row = []);
                (row ?? rows[^1]).Add(bar);
            }
        }
        return rows;
    }

    public static double TotalHeight(IReadOnlyList<TrackRow> rows) => rows.Count == 0 ? HeaderHeight : rows[^1].Bottom;

    public static TrackRow? RowAt(IReadOnlyList<TrackRow> rows, double y) =>
        rows.FirstOrDefault(r => y >= r.Top && y < r.Bottom && !r.IsDivider);
}
