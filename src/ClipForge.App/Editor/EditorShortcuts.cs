using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Editor;

/// <summary>One editor shortcut: the key, what it's called, and what it does.</summary>
public sealed record EditorShortcut(Key Key, ModifierKeys Modifiers, string Keys, string Label, Action<EditorViewModel> Run);

/// <summary>
/// The editor's keyboard map, kept as data so the "?" help list and the key
/// handler can't disagree.
/// </summary>
public static class EditorShortcuts
{
    public static IReadOnlyList<EditorShortcut> All { get; } =
    [
        new(Key.Space, ModifierKeys.None, "Space", "Play or pause", vm => vm.PlayPause()),
        new(Key.L, ModifierKeys.None, "L", "Play forward (press again to go faster)", vm => vm.ShuttleForward()),
        new(Key.K, ModifierKeys.None, "K", "Stop", vm => vm.ShuttleStop()),
        new(Key.J, ModifierKeys.None, "J", "Play backward (press again to go faster)", vm => vm.ShuttleBackward()),
        new(Key.Left, ModifierKeys.None, "←", "Back one frame", vm => vm.StepFrames(-1)),
        new(Key.Right, ModifierKeys.None, "→", "Forward one frame", vm => vm.StepFrames(1)),
        new(Key.Left, ModifierKeys.Shift, "Shift+←", "Back five frames", vm => vm.StepFrames(-5)),
        new(Key.Right, ModifierKeys.Shift, "Shift+→", "Forward five frames", vm => vm.StepFrames(5)),
        new(Key.Up, ModifierKeys.None, "↑", "Previous cut", vm => vm.JumpCut(-1)),
        new(Key.Down, ModifierKeys.None, "↓", "Next cut", vm => vm.JumpCut(1)),
        new(Key.Home, ModifierKeys.None, "Home", "Go to start", vm => vm.Seek(0)),
        new(Key.End, ModifierKeys.None, "End", "Go to end", vm => vm.GoToEnd()),
        new(Key.S, ModifierKeys.None, "S", "Split at playhead", vm => vm.SplitCommand.Execute(null)),
        new(Key.Q, ModifierKeys.None, "Q", "Trim clip start to playhead", vm => vm.TrimStartToPlayheadCommand.Execute(null)),
        new(Key.W, ModifierKeys.None, "W", "Trim clip end to playhead", vm => vm.TrimEndToPlayheadCommand.Execute(null)),
        new(Key.Delete, ModifierKeys.None, "Delete", "Delete what's selected", vm => vm.DeleteCommand.Execute(null)),
        new(Key.Back, ModifierKeys.None, "Backspace", "Delete what's selected", vm => vm.DeleteCommand.Execute(null)),
        new(Key.I, ModifierKeys.None, "I", "Mark in", vm => vm.SetMarkIn()),
        new(Key.O, ModifierKeys.None, "O", "Mark out", vm => vm.SetMarkOut()),
        new(Key.X, ModifierKeys.None, "X", "Remove the section between in and out", vm => vm.DeleteMarkedRangeCommand.Execute(null)),
        new(Key.M, ModifierKeys.None, "M", "Add marker", vm => vm.AddMarkerCommand.Execute(null)),
        new(Key.D, ModifierKeys.Control, "Ctrl+D", "Duplicate the selected clip or blur", vm => vm.DuplicateCommand.Execute(null)),
        new(Key.Z, ModifierKeys.Control, "Ctrl+Z", "Undo", vm => vm.UndoCommand.Execute(null)),
        new(Key.Y, ModifierKeys.Control, "Ctrl+Y", "Redo", vm => vm.RedoCommand.Execute(null)),
        new(Key.Z, ModifierKeys.Control | ModifierKeys.Shift, "Ctrl+Shift+Z", "Redo", vm => vm.RedoCommand.Execute(null)),
        new(Key.OemPlus, ModifierKeys.None, "+", "Zoom timeline in", vm => vm.ZoomTimeline(1.5)),
        new(Key.OemMinus, ModifierKeys.None, "−", "Zoom timeline out", vm => vm.ZoomTimeline(1 / 1.5)),
        new(Key.OemBackslash, ModifierKeys.None, "\\", "Fit timeline to window", vm => vm.FitTimeline()),
        new(Key.Oem5, ModifierKeys.None, "\\", "Fit timeline to window", vm => vm.FitTimeline()),
        new(Key.N, ModifierKeys.None, "N", "Snapping on or off", vm => vm.Snapping = !vm.Snapping),
        new(Key.T, ModifierKeys.None, "T", "Add a transition on the nearest cut", vm => vm.AddTransitionCommand.Execute(null)),
        new(Key.T, ModifierKeys.Control, "Ctrl+T", "Add text at the playhead", vm => vm.AddTextCommand.Execute(null)),
        new(Key.C, ModifierKeys.None, "C", "Add a caption at the playhead", vm => vm.AddCaptionCommand.Execute(null)),
        new(Key.B, ModifierKeys.None, "B", "Blur part of the picture", vm => vm.ToggleBlurToolCommand.Execute(null)),
        new(Key.F, ModifierKeys.None, "F", "Freeze the frame for 2 seconds", vm => vm.FreezeFrameCommand.Execute(null)),
        new(Key.Space, ModifierKeys.Shift, "Shift+Space", "Render a preview with every effect", vm => vm.RenderPreviewCommand.Execute(null)),
        new(Key.R, ModifierKeys.None, "R", "Record a voiceover (press again to stop)", vm => vm.RecordVoiceoverCommand.Execute(null)),
        new(Key.OemOpenBrackets, ModifierKeys.None, "[", "Previous keyframe of the selected item", vm => vm.StepKeyframe(-1)),
        new(Key.OemCloseBrackets, ModifierKeys.None, "]", "Next keyframe of the selected item", vm => vm.StepKeyframe(1)),
    ];

    /// <summary>Distinct entries for the help list (same action on two keys shows once).</summary>
    public static IReadOnlyList<EditorShortcut> ForHelp { get; } =
        All.GroupBy(s => s.Label).Select(g => g.First()).ToList();

    public static bool TryRun(EditorViewModel vm, Key key, ModifierKeys modifiers)
    {
        var match = All.FirstOrDefault(s => s.Key == key && s.Modifiers == modifiers);
        if (match is null)
            return false;
        match.Run(vm);
        return true;
    }
}
