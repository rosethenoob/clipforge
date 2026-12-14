using System.Collections.Generic;
using ClipForge.Core.Editing;

namespace ClipForge.App.Editor;

/// <summary>
/// What the timeline control asks of its owner. Every mouse action ends up in
/// one of these calls, the same paths the keyboard commands use, so mouse and
/// keyboard edits behave identically and are undoable the same way.
/// </summary>
public interface ITimelineHost
{
    void Seek(long time);
    void SelectClip(string? clipId, bool additive);
    void SelectClips(IReadOnlyCollection<string> clipIds);

    /// <summary>Starts a drag: edits until <see cref="EndGesture"/> are applied to the state at this moment and form one undo step.</summary>
    void BeginGesture(string kind);
    void EndGesture();

    /// <summary>Trims a clip edge by <paramref name="delta"/> from where the gesture started; returns the delta actually applied.</summary>
    long TrimClip(string clipId, bool startEdge, long delta);

    /// <summary>
    /// Moves (or copies) a clip to <paramref name="slot"/>: the gap before
    /// clip <c>slot</c> in the current order (0 = start, clip count = end).
    /// </summary>
    void MoveClip(string clipId, int slot, bool copy);

    /// <summary>Opens the clip's settings (double-click).</summary>
    void Inspect(string clipId);

    /// <summary>Selects the transition on the cut after <paramref name="afterClipId"/> (and, with <paramref name="inspect"/>, opens its settings).</summary>
    void SelectTransition(string afterClipId, bool inspect);

    /// <summary>
    /// Moves a free-placed item (lane audio or overlay) so it starts at
    /// <paramref name="start"/>, optionally onto another lane, relative to the
    /// gesture's starting state. Returns where it actually landed.
    /// </summary>
    long MoveItem(string itemId, long start, string? laneId);

    /// <summary>Trims a free-placed item's edge by <paramref name="delta"/> from the gesture start; returns what was applied.</summary>
    long TrimItem(string itemId, TrimEdge edge, long delta);

    /// <summary>Sets a transition's length during a drag (relative to the gesture start).</summary>
    void ResizeTransition(string afterClipId, long duration);

    /// <summary>Media from the bin dropped on a row: <paramref name="time"/> for free rows, <paramref name="slot"/> for the main track.</summary>
    void DropMedia(string mediaId, string rowKey, long time, int slot);

    /// <summary>Files dropped from Explorer; they're added to the project first.</summary>
    void DropFiles(IReadOnlyList<string> paths, string rowKey, long time, int slot);
}
