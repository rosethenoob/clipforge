using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.Core.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

public enum LibraryKindFilter { Clips, Screenshots, Sessions, Everything }

/// <summary>
/// Library screen: search, filter, sort, and per-clip actions. Queries run on
/// the thread pool so typing in the search box never stalls the UI.
/// </summary>
public sealed partial class LibraryViewModel : ObservableObject
{
    private const string AllGames = "All games";
    private const string AllTags = "All tags";
    private readonly AppServices _services;
    private int _queryVersion;

    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _selectedGame = AllGames;
    [ObservableProperty] private ClipSort _sort = ClipSort.Newest;
    [ObservableProperty] private bool _favoritesOnly;
    [ObservableProperty] private string? _selectedTag = AllTags;
    [ObservableProperty] private bool _hasTags;
    [ObservableProperty] private DateFilter _dates;
    // The two boxes shown for "Pick dates", as typed.
    [ObservableProperty] private string _dateFrom = "";
    [ObservableProperty] private string _dateTo = "";
    [ObservableProperty] private string _dateProblem = "";
    /// <summary>Anything besides the kind of item narrows the list.</summary>
    [ObservableProperty] private bool _hasFilters;
    [ObservableProperty] private LibraryKindFilter _kind = LibraryKindFilter.Clips;
    [ObservableProperty] private bool _isGridView = true;
    private ClipItemViewModel? _selected;
    private bool _replacingItems;
    private bool _refreshing;
    [ObservableProperty] private string _emptyText = "";
    [ObservableProperty] private string _summary = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _editTitle = "";
    [ObservableProperty] private string _editTags = "";
    [ObservableProperty] private string _editNotes = "";

    /// <summary>
    /// Most rows the list shows at once. The grid is virtualised, so this caps
    /// the query and the in-memory list, not what's on screen.
    /// </summary>
    private const int MaxShown = 5000;

    /// <summary>Replaced as a whole on each refresh (see RefreshAsync).</summary>
    [ObservableProperty] private ObservableCollection<ClipItemViewModel> _items = [];
    public ObservableCollection<string> Games { get; } = [AllGames];
    public ObservableCollection<string> Tags { get; } = [AllTags];
    public IReadOnlyList<DateFilter> DateOptions { get; } = Enum.GetValues<DateFilter>();
    /// <summary>A date the way this PC writes it, to show what the date boxes expect.</summary>
    public string DateExample { get; } = DateTime.Today.ToString("d", CultureInfo.CurrentCulture);
    public IReadOnlyList<ClipSort> SortOptions { get; } = Enum.GetValues<ClipSort>();
    public IReadOnlyList<LibraryKindFilter> KindOptions { get; } = Enum.GetValues<LibraryKindFilter>();

    /// <summary>Set by the view from ListBox.SelectedItems (not bindable in WPF).</summary>
    public IList<ClipItemViewModel> MultiSelection
    {
        get => _multiSelection;
        set
        {
            if (_refreshing)
                return; // the list loses and regains its selection; RefreshAsync sets the result
            var sameItems = value.Select(i => i.Id).ToHashSet().SetEquals(_multiSelection.Select(i => i.Id));
            _multiSelection = value;
            OnPropertyChanged(nameof(HasSeveral));
            OnPropertyChanged(nameof(SeveralText));
            if (!sameItems) // a refresh makes new items for the same clips, and must not wipe what's being typed
                ShowSharedTags();
        }
    }

    private IList<ClipItemViewModel> _multiSelection = [];

    /// <summary>Several items are selected, so the side panel edits their tags together instead of one clip's details.</summary>
    public bool HasSeveral => MultiSelection.Count > 1;
    public string SeveralText => $"{MultiSelection.Count} items selected, {Formatting.Size(MultiSelection.Sum(i => i.Record.SizeBytes))}";

    /// <summary>The tags that all selected items have, as one editable line.</summary>
    [ObservableProperty] private string _sharedTagsText = "";
    /// <summary>Which tags only some of them have. Those aren't touched.</summary>
    [ObservableProperty] private string _otherTagsText = "";
    [ObservableProperty] private string _sharedTagsResult = "";

    /// <summary>Asks the view to select these again after the list was replaced.</summary>
    public event Action<IReadOnlyList<ClipItemViewModel>>? SelectionRestored;

    private SharedTags SharedTagsNow() => SharedTags.Of(MultiSelection.Select(i => i.Record.Tags).ToList());

    private void ShowSharedTags()
    {
        var tags = SharedTagsNow();
        SharedTagsText = string.Join(", ", tags.OnAll);
        OtherTagsText = tags.OnSome.Count > 0 ? "Only some of them have: " + string.Join(", ", tags.OnSome) : "";
        SharedTagsResult = "";
    }

    [RelayCommand]
    private async Task SaveSharedTags()
    {
        if (!HasSeveral)
            return;
        var (add, remove) = SharedTagsNow().ChangesTo(SharedTagsText);
        if (add.Count + remove.Count > 0)
        {
            var ids = MultiSelection.Select(i => i.Id).ToList();
            await Task.Run(() => _services.Clips.ChangeTags(ids, add, remove));
            await RefreshAsync();
        }
        ShowSharedTags();
        SharedTagsResult = "Saved.";
    }

    public PlayableMedia Playable => _services.Playable;
    public void Log(string message) => _services.Log(message);

    /// <summary>Smaller copies: the strip at the bottom of the page.</summary>
    public ShareService Share => _services.Share;

    /// <summary>The Transcript section of the details pane.</summary>
    public TranscriptPanelViewModel Transcript { get; }

    /// <summary>Raised when a clip should open in the editor.</summary>
    public event Action<ClipRecord>? EditRequested;

    /// <summary>Raised when the selected clips should open in the editor one after another.</summary>
    public event Action<IReadOnlyList<ClipRecord>>? MontageRequested;

    /// <summary>Raised to open a screenshot on the Mark up page.</summary>
    public event Action<ClipRecord>? MarkupRequested;

    public LibraryViewModel(AppServices services)
    {
        _services = services;
        Transcript = new TranscriptPanelViewModel(services);
        services.LibraryChanged += () => Formatting.OnUi(() => _ = RefreshAsync());
        services.Share.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(ShareService.IsRunning))
                return;
            OnPropertyChanged(nameof(CanMakeCopy));
        };
        _ = RefreshAsync();
    }

    partial void OnSearchChanged(string value) => _ = RefreshAsync();
    partial void OnSelectedGameChanged(string value) => _ = RefreshAsync();
    partial void OnSortChanged(ClipSort value) => _ = RefreshAsync();
    partial void OnFavoritesOnlyChanged(bool value) => _ = RefreshAsync();
    partial void OnSelectedTagChanged(string? value) => _ = RefreshAsync();
    partial void OnDatesChanged(DateFilter value) => _ = RefreshAsync();
    partial void OnDateFromChanged(string value) => _ = RefreshAsync();
    partial void OnDateToChanged(string value) => _ = RefreshAsync();
    partial void OnKindChanged(LibraryKindFilter value) => _ = RefreshAsync();

    /// <summary>
    /// The clip in the details pane. A refresh makes a new item for the same clip; then whatever is being typed stays,
    /// and only fields the user hasn't touched show the new values.
    /// </summary>
    public ClipItemViewModel? Selected
    {
        get => _selected;
        set
        {
            // The list clears its selection while the items are swapped. Passing that on would empty and close the
            // details pane, and with it take the focus from the box being typed in.
            if (_replacingItems || ReferenceEquals(_selected, value))
                return;
            var before = _selected is not null && _selected.Id == value?.Id ? _selected : null;
            _selected = value;
            if (before is null)
            {
                IsTrimming = false; // the range belongs to the clip it was set on
                TrimMessage = "";
            }
            if (before is null || EditTitle.Trim() == before.Title)
                EditTitle = value?.Title ?? "";
            if (before is null || SharedTags.Split(EditTags).SequenceEqual(before.Record.Tags))
                EditTags = value?.Tags ?? "";
            if (before is null || EditNotes.Trim() == before.Record.Notes.Trim())
                EditNotes = value?.Record.Notes ?? "";
            OnPropertyChanged();
            Transcript.Show(value?.Record, Search);
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        // Version stamp: if the user keeps typing, only the newest query's
        // results are applied (older ones finishing late are discarded).
        var version = ++_queryVersion;
        var tag = SelectedTag is null or AllTags ? null : SelectedTag;
        var (from, to) = DateRange.Resolve(Dates, DateOnly.FromDateTime(DateTime.Today), TimeZoneInfo.Local, ParseDate(DateFrom), ParseDate(DateTo));
        DateProblem = Dates == DateFilter.Custom && (IsBadDate(DateFrom) || IsBadDate(DateTo)) ? $"Type dates like {DateExample}" : "";
        HasFilters = !string.IsNullOrWhiteSpace(Search) || FavoritesOnly || SelectedGame != AllGames || tag is not null || Dates != DateFilter.AnyTime;
        var query = new ClipQuery
        {
            Search = Search,
            Game = SelectedGame == AllGames ? null : SelectedGame,
            FavoritesOnly = FavoritesOnly,
            Tag = tag,
            FromUtc = from,
            ToUtc = to,
            Sort = Sort,
            Kinds = Kind switch
            {
                LibraryKindFilter.Screenshots => [ClipKind.Screenshot],
                LibraryKindFilter.Sessions => [ClipKind.Recording],
                LibraryKindFilter.Everything => [ClipKind.Clip, ClipKind.Export, ClipKind.Recording, ClipKind.Screenshot],
                _ => [ClipKind.Clip, ClipKind.Export],
            },
            Limit = MaxShown,
        };
        // The presence check flags files deleted or moved outside ClipForge as soon as the
        // list is shown, not only at the next rescan. On the pool: File.Exists can stall on
        // a sleeping or unplugged drive.
        var search = Search;
        var (rows, games, tags, said) = await Task.Run(() => (
            ClipPresence.Reconcile(_services.Clips, _services.Clips.Query(query)).Rows,
            _services.Clips.ListGames(),
            _services.Clips.ListTags(),
            _services.Transcription.Transcripts.Snippets(search)));
        if (version != _queryVersion)
            return;

        var selectedId = Selected?.Id;
        var selectedIds = MultiSelection.Select(i => i.Id).ToHashSet();
        // One swap instead of Clear + thousands of Adds: the list re-lays out once.
        _replacingItems = _refreshing = true;
        try
        {
            Items = new ObservableCollection<ClipItemViewModel>(rows.Where(r => r.Status != ClipStatus.Processing).Select(r => new ClipItemViewModel(r)
            {
                SaidSnippet = said.TryGetValue(r.Id, out var snippet) && !MatchesMetadata(r, search) ? "Said: " + snippet : "",
            }));
            _replacingItems = false;
            Selected = Items.FirstOrDefault(i => i.Id == selectedId);
            if (selectedIds.Count > 1)
                SelectionRestored?.Invoke(Items.Where(i => selectedIds.Contains(i.Id)).ToList());
        }
        finally
        {
            _replacingItems = _refreshing = false;
        }
        MultiSelection = Items.Where(i => selectedIds.Contains(i.Id)).ToList();
        Transcript.Show(Selected?.Record, search);

        var currentGame = SelectedGame;
        foreach (var game in games.Where(g => !Games.Contains(g)))
            Games.Add(game);
        SelectedGame = currentGame;
        UpdateTagList(tags);

        Summary = (Items.Count == 0 ? "0 items" : Items.Count == 1 ? "1 item" : $"{Items.Count:N0} items · {Formatting.Size(Items.Sum(i => i.Record.SizeBytes))}")
            + (rows.Count >= MaxShown ? $" · showing the newest {MaxShown:N0}. Search or filter to find older ones." : "");
        EmptyText = Items.Count > 0 ? ""
            : HasFilters ? "Nothing matches those filters."
            : Kind == LibraryKindFilter.Screenshots ? $"No screenshots yet. Press {_services.Settings.Hotkeys.Screenshot} while you play to take one."
            : Kind == LibraryKindFilter.Sessions ? $"No session recordings yet. Press {_services.Settings.Hotkeys.ToggleRecording} to record a whole session."
            : $"No clips yet. Turn on instant replay, play, and press {_services.Settings.Hotkeys.SaveReplay} when something good happens.";
    }

    private static DateOnly? ParseDate(string text) =>
        DateOnly.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AllowWhiteSpaces, out var date) ? date : null;

    private static bool IsBadDate(string text) => !string.IsNullOrWhiteSpace(text) && ParseDate(text) is null;

    /// <summary>
    /// Makes the tag drop-down match the tags in use. Edited in place, because replacing the list would drop the
    /// choice. If the chosen tag is gone (its last clip was retagged), the filter goes back to all tags.
    /// </summary>
    private void UpdateTagList(IReadOnlyList<string> tags)
    {
        foreach (var gone in Tags.Skip(1).Except(tags, StringComparer.OrdinalIgnoreCase).ToList())
            Tags.Remove(gone);
        for (var i = 0; i < tags.Count; i++)
        {
            if (!Tags.Contains(tags[i], StringComparer.OrdinalIgnoreCase))
                Tags.Insert(Math.Min(i + 1, Tags.Count), tags[i]);
        }
        HasTags = tags.Count > 0;
        SelectedTag ??= AllTags; // the drop-down clears its choice when that item is removed
    }

    [RelayCommand]
    private void ClearFilters()
    {
        Search = "";
        FavoritesOnly = false;
        SelectedGame = AllGames;
        SelectedTag = AllTags;
        Dates = DateFilter.AnyTime;
        DateFrom = DateTo = "";
    }

    /// <summary>Whether a search hit came from the clip's own details (the same columns ClipRepository searches).</summary>
    private static bool MatchesMetadata(ClipRecord record, string search)
    {
        var needle = search.Trim();
        return needle.Length == 0
            || record.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || record.Game.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || record.Notes.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || record.FilePath.Contains(needle, StringComparison.OrdinalIgnoreCase)
            || record.Tags.Any(t => t.Contains(needle, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Shows one file's Library entry, selected (Sessions' Transcript button):
    /// clears the filters and switches to the filter that lists it.
    /// </summary>
    public async Task ShowAsync(string filePath)
    {
        var record = _services.Clips.GetByPath(filePath);
        if (record is null)
            return;
        ClearFilters();
        Kind = record.Kind == ClipKind.Recording ? LibraryKindFilter.Sessions : LibraryKindFilter.Everything;
        await RefreshAsync();
        Selected = Items.FirstOrDefault(i => i.Id == record.Id);
    }

    [RelayCommand]
    private async Task Rescan()
    {
        if (_services.Media is null)
            return;
        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _services.Library.ScanAsync(_services.LibraryRoot));
            Summary = $"Rescan done: {result.Added} added, {result.MarkedMissing} missing, {result.Restored} found again.";
            await RefreshAsync();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void ToggleFavorite(ClipItemViewModel? item)
    {
        foreach (var target in Targets(item))
            Update(target, new ClipMarks { IsFavorite = !target.IsFavorite });
    }

    [RelayCommand]
    private void ToggleProtected(ClipItemViewModel? item)
    {
        foreach (var target in Targets(item))
            Update(target, new ClipMarks { IsProtected = !target.IsProtected });
    }

    /// <summary>
    /// Hands files that may be the user's own to automatic cleanup, or takes them back. The whole selection gets the
    /// same answer: flipping each one would take back the files in a mixed selection that were already handed over.
    /// </summary>
    [RelayCommand]
    private void ToggleCleanup(ClipItemViewModel? item)
    {
        var targets = Targets(item).Where(t => t.CanReleaseToCleanup).ToList();
        var release = targets.Any(t => !t.IsReleasedToCleanup);
        foreach (var target in targets)
            Update(target, new ClipMarks { Origin = release ? ClipOrigin.Released : ClipOrigin.Unknown });
    }

    [RelayCommand]
    private void SaveDetails()
    {
        if (Selected is null)
            return;
        var tags = SharedTags.Split(EditTags);
        var tagsChanged = !tags.SequenceEqual(Selected.Record.Tags);
        Update(Selected, new ClipMarks { Notes = EditNotes.Trim(), Tags = tags });
        Rename(Selected, EditTitle.Trim());
        if (tagsChanged)
            _ = RefreshAsync(); // the tag filter lists the tags in use
    }

    /// <summary>Adds and removes tags on everything selected, without touching tags only some of it has.</summary>
    [RelayCommand]
    private async Task EditSelectedTags(ClipItemViewModel? item)
    {
        var targets = Targets(item).ToList();
        if (targets.Count == 0)
            return;
        var dialog = new Views.TagsDialog(TagChoice.For(targets.Select(t => t.Record.Tags).ToList(), _services.Clips.ListTags()), targets.Count);
        if (!Dialogs.ShowOwned(dialog))
            return;
        var add = dialog.Choices.Where(c => c.IsAdded).Select(c => c.Name).Concat(SharedTags.Split(dialog.NewTags)).ToList();
        var remove = dialog.Choices.Where(c => c.IsRemoved).Select(c => c.Name).ToList();
        var ids = targets.Select(t => t.Id).ToList();
        if (add.Count + remove.Count == 0)
            return;
        await Task.Run(() => _services.Clips.ChangeTags(ids, add, remove));
        await RefreshAsync();
    }

    /// <summary>Renames the FILE as well as the title, so names match in Explorer.</summary>
    private void Rename(ClipItemViewModel item, string newTitle)
    {
        try
        {
            item.Record = _services.Library.Rename(item.Record, newTitle);
        }
        catch (RenameFailedException ex)
        {
            Dialogs.Tell("Can't rename this file", ex.Message);
        }
    }

    [RelayCommand]
    private void Reveal(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { } target)
            ClipActions.RevealInExplorer(target.Record.FilePath);
    }

    /// <summary>Puts the clips on the clipboard with one mixed sound track, to paste into a chat (see <see cref="ShareCopies"/>).</summary>
    [RelayCommand]
    private async Task CopyFile(ClipItemViewModel? item)
    {
        var files = GetShareFilesAsync(Targets(item));
        if (await Task.WhenAny(files, Task.Delay(300)) != files)
            Summary = "Getting it ready to share…";
        PutOnClipboard(await files);
    }

    /// <summary>For video editors that can use game, mic and app sound separately.</summary>
    [RelayCommand]
    private void CopyOriginal(ClipItemViewModel? item) => PutOnClipboard(Targets(item).Select(t => t.Record.FilePath));

    /// <summary>The files to hand to other apps: each with only its mixed sound track.</summary>
    public Task<string[]> GetShareFilesAsync(IEnumerable<ClipItemViewModel> clips) =>
        Task.WhenAll(clips.Select(c => _services.ShareCopies.GetAsync(c.Record.FilePath, c.Record.AudioTracks)).ToList());

    private void PutOnClipboard(IEnumerable<string> files)
    {
        var copied = ClipboardFiles.Copy(files);
        Summary = copied switch
        {
            0 => "Couldn't copy. The file is missing or the clipboard is busy.",
            1 => "File copied. Paste it wherever you want to share it.",
            _ => $"{copied} files copied. Paste them wherever you want to share them.",
        };
    }

    /// <summary>One at a time: two encodes at once would both take longer than one after the other.</summary>
    public bool CanMakeCopy => !Share.IsRunning;

    /// <summary>Called by the view, because a menu command can't carry both the clip and the size.</summary>
    public void MakeCopy(ClipItemViewModel? item, int megabytes)
    {
        if ((item ?? Selected) is { IsVideo: true, IsMissing: false } target)
            _ = Share.MakeSmallerCopyAsync(target.Record, megabytes);
    }

    /// <summary>Called by the view, like <see cref="MakeCopy"/>.</summary>
    public void MakeGif(ClipItemViewModel? item, ClipForge.Core.Media.GifSize size)
    {
        if ((item ?? Selected) is { IsVideo: true, IsMissing: false } target)
            _ = Share.MakeGifAsync(target.Record, size);
    }

    [RelayCommand]
    private void CopyPath(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { } target)
            Clipboard.SetText(target.Record.FilePath);
    }

    [RelayCommand]
    private void OpenExternally(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { } target && File.Exists(target.Record.FilePath))
            ShellOpen.Open(target.Record.FilePath);
    }

    [RelayCommand]
    private void OpenWith(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { } target && File.Exists(target.Record.FilePath))
            ShellOpen.ChooseApp(target.Record.FilePath);
    }

    [RelayCommand]
    private void Edit(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { IsVideo: true, IsMissing: false } target)
            EditRequested?.Invoke(target.Record);
    }

    /// <summary>Opens a screenshot on the Mark up page. Saving there makes a copy; the original isn't changed.</summary>
    [RelayCommand]
    private void Annotate(ClipItemViewModel? item)
    {
        if ((item ?? Selected) is { IsVideo: false, IsMissing: false } target)
            MarkupRequested?.Invoke(target.Record);
    }

    /// <summary>Opens the selected clips as one edit, oldest first so the montage plays in the order things happened.</summary>
    [RelayCommand]
    private void MakeMontage(ClipItemViewModel? item)
    {
        var clips = Targets(item).Where(t => t is { IsVideo: true, IsMissing: false })
            .Select(t => t.Record).OrderBy(r => r.CreatedUtc).ToList();
        if (clips.Count > 0)
            MontageRequested?.Invoke(clips);
    }

    /// <summary>
    /// Sends files to the Recycle Bin (recoverable) after confirmation.
    /// Protected clips are skipped unless the user unprotects them first.
    /// </summary>
    [RelayCommand]
    private Task Delete(ClipItemViewModel? item) => DeleteAsync(item, permanently: false);

    /// <summary>Like Delete, but skips the Recycle Bin, for people who'd empty it right after anyway.</summary>
    [RelayCommand]
    private Task DeletePermanently(ClipItemViewModel? item) => DeleteAsync(item, permanently: true);

    private async Task DeleteAsync(ClipItemViewModel? item, bool permanently)
    {
        var targets = Targets(item).ToList();
        if (targets.Count == 0)
            return;
        var protectedCount = targets.Count(t => t.IsProtected);
        targets = targets.Where(t => !t.IsProtected).ToList();
        if (targets.Count == 0)
        {
            Dialogs.Tell("Nothing was deleted", "Protected clips can't be deleted. Unprotect them first.");
            return;
        }
        var verb = permanently ? "Delete permanently" : "Delete";
        var title = targets.Count == 1 ? $"{verb} \"{targets[0].Title}\"?" : $"{verb} {targets.Count} items?";
        var details = (permanently, targets.Count == 1) switch
        {
            (true, true) => "It skips the Recycle Bin, so you can't get it back.",
            (true, false) => "They skip the Recycle Bin, so you can't get them back.",
            (false, true) => "It goes to the Recycle Bin.",
            (false, false) => "They go to the Recycle Bin.",
        };
        if (protectedCount > 0)
            details += protectedCount == 1 ? "\n\n1 protected item will be kept." : $"\n\n{protectedCount} protected items will be kept.";
        if (targets.Any(t => t.Record.Kind == ClipKind.Recording))
            details += "\n\nThe session's bookmarks go too. Clips you made from them stay.";
        details += EditUse.Warning(_services.Library, targets.Select(t => t.Record.FilePath).ToList());
        if (!Dialogs.Confirm(title, details, verb, destructive: true))
            return;

        await Task.Run(() =>
        {
            foreach (var target in targets)
            {
                try
                {
                    if (permanently)
                        _services.Library.DeletePermanently(target.Record);
                    else
                        _services.Library.Delete(target.Record);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
                {
                    // Left in the library; the user can retry.
                }
            }
        });
        _services.NotifyLibraryChanged(); // refreshes this list and the Sessions page
    }

    /// <summary>
    /// Takes entries out of the Library without touching their files, after confirmation. Works whether or not the
    /// file is still there; a rescan won't bring them back (<see cref="ClipLibrary.RemoveFromLibrary"/>).
    /// </summary>
    [RelayCommand]
    private void RemoveFromLibrary(ClipItemViewModel? item)
    {
        var targets = Targets(item).ToList();
        if (targets.Count == 0)
            return;
        var title = targets.Count == 1 ? $"Remove \"{targets[0].Title}\" from the Library?" : $"Remove {targets.Count} items from the Library?";
        var details = targets.Count == 1
            ? "The file stays where it is, and ClipForge won't add it again when it scans your folders."
            : "The files stay where they are, and ClipForge won't add them again when it scans your folders.";
        if (targets.Any(t => t.Record.Kind == ClipKind.Recording))
            details += "\n\nA session's bookmarks are removed with it. Clips you made from them stay.";
        if (targets.Any(t => t.IsProtected || t.Record.IsFavorite))
            details += "\n\nFavorites, protection, tags and notes on these items are lost.";
        if (!Dialogs.Confirm(title, details, "Remove", destructive: true))
            return;
        foreach (var target in targets)
            _services.Library.RemoveFromLibrary(target.Record);
        _services.NotifyLibraryChanged();
    }

    private IEnumerable<ClipItemViewModel> Targets(ClipItemViewModel? item)
    {
        // A context-menu click on an item that's part of a multi-selection acts on the whole selection.
        if (item is not null && !MultiSelection.Contains(item))
            return [item];
        if (MultiSelection.Count > 0)
            return MultiSelection.ToList();
        return Selected is null ? [] : [Selected];
    }

    private void Update(ClipItemViewModel item, ClipMarks marks)
    {
        if (_services.Library.SetMarks(item.Id, marks) is { } updated)
            item.Record = updated;
    }
}
