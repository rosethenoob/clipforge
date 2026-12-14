namespace ClipForge.Core.Editing;

/// <summary>
/// Undo/redo as a stack of immutable snapshots.
/// </summary>
/// <remarks>
/// Snapshots instead of reversible commands: every edit already produces a new
/// immutable <see cref="Timeline"/>, so remembering the old one is all undo
/// needs, and there is no inverse logic to get wrong. Unchanged parts are
/// shared between snapshots, so memory stays small.
///
/// A drag sends many small edits; passing the same <c>mergeKey</c> for each
/// folds them into one undo step, so Ctrl+Z undoes the whole drag.
/// </remarks>
public sealed class EditHistory<T> where T : class
{
    private readonly int _limit;
    private readonly List<(T State, string Label)> _undo = [];
    private readonly List<(T State, string Label)> _redo = [];
    private string? _openMergeKey;

    public EditHistory(T initial, int limit = 200)
    {
        Current = initial;
        _limit = Math.Max(1, limit);
    }

    public T Current { get; private set; }
    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoLabel => CanUndo ? _undo[^1].Label : null;
    public string? RedoLabel => CanRedo ? _redo[^1].Label : null;

    /// <summary>Raised after any change of <see cref="Current"/>.</summary>
    public event Action? Changed;

    /// <summary>Records a new state. Same-reference states are ignored (the edit was a no-op).</summary>
    public void Do(string label, T next, string? mergeKey = null)
    {
        if (ReferenceEquals(next, Current))
            return;
        var merging = mergeKey is not null && mergeKey == _openMergeKey && _undo.Count > 0;
        if (!merging)
        {
            _undo.Add((Current, label));
            if (_undo.Count > _limit)
                _undo.RemoveAt(0);
        }
        _openMergeKey = mergeKey;
        _redo.Clear();
        Current = next;
        Changed?.Invoke();
    }

    /// <summary>
    /// Adds something learned about the edit (such as a file's track names) to every remembered state, so it isn't an
    /// undo step of its own and undo can't lose it.
    /// </summary>
    public void Amend(Func<T, T> change)
    {
        for (var i = 0; i < _undo.Count; i++)
            _undo[i] = (change(_undo[i].State), _undo[i].Label);
        for (var i = 0; i < _redo.Count; i++)
            _redo[i] = (change(_redo[i].State), _redo[i].Label);
        Current = change(Current);
        Changed?.Invoke();
    }

    /// <summary>Ends a merge group, so the next edit with the same key starts a new step.</summary>
    public void EndMerge() => _openMergeKey = null;

    public bool Undo()
    {
        if (!CanUndo)
            return false;
        var (state, label) = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        _redo.Add((Current, label));
        Current = state;
        _openMergeKey = null;
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo)
            return false;
        var (state, label) = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        _undo.Add((Current, label));
        Current = state;
        _openMergeKey = null;
        Changed?.Invoke();
        return true;
    }

    /// <summary>Starts over from <paramref name="state"/> (opening another project).</summary>
    public void Reset(T state)
    {
        _undo.Clear();
        _redo.Clear();
        _openMergeKey = null;
        Current = state;
        Changed?.Invoke();
    }
}
