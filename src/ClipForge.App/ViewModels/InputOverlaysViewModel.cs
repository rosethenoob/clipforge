using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Input;
using System.Windows.Threading;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Engine;
using ClipForge.Core.Plugins;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

public enum OverlayKind
{
    All,
    Keyboard,
    Mouse,
    Controller,
}

/// <summary>A preset in the picker.</summary>
public sealed partial class OverlayPresetRow(InputOverlayPreset preset) : ObservableObject
{
    [ObservableProperty] private BitmapSource? _picture;

    public InputOverlayPreset Preset { get; } = preset;
    public string Name => Preset.Name;

    public string Details
    {
        get
        {
            var parts = new List<string>();
            if (Preset.Layout.UsesKeyboard)
                parts.Add("Keyboard");
            if (Preset.Layout.UsesMouse)
                parts.Add("Mouse");
            if (Preset.Layout.UsesGamepad)
                parts.Add("Controller");
            if (Preset.Images.Count > 1)
                parts.Add($"{Preset.Images.Count} looks");
            return (Preset.IsMine ? "Yours: " : "") + string.Join(", ", parts).ToLowerInvariant();
        }
    }
}

/// <summary>
/// The Input Overlay part of the Plugins panel on the Preview page.
/// </summary>
/// <remarks>
/// SAVING: there's no Save button. A change goes to the engine at most every <see cref="LiveInterval"/>, so
/// dragging looks smooth, and into the settings file once nothing has changed for <see cref="SaveDelay"/>.
///
/// PROFILES: the panel edits one list at a time, the default one or a game profile's (<see cref="Target"/>). It
/// doesn't have to be the list in use, and then nothing is sent to the engine: it would end up in clips. The panel
/// starts with the list in use each time the page opens, and never switches by itself while it's open. Otherwise
/// closing a game could swap the list under someone who is still placing its overlays.
///
/// UNDO: every list has its own history, kept until ClipForge closes. A list that changed somewhere else (a restored
/// backup) starts over, because undoing would bring back overlays that nobody on this page removed.
/// </remarks>
public sealed partial class InputOverlaysViewModel : ObservableObject
{
    private static readonly TimeSpan LiveInterval = TimeSpan.FromMilliseconds(66);
    private static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(600);

    private readonly AppServices _services;
    private readonly DispatcherTimer _liveTimer = new() { Interval = LiveInterval };
    private readonly DispatcherTimer _saveTimer = new() { Interval = SaveDelay };
    private List<OverlayPresetRow> _rows = [];
    private double _pictureWidth;
    private double _pictureHeight;
    private bool _replacesSelected;
    private bool _syncingTargets;
    private string _targetId = DefaultTarget;
    private string _followedId = DefaultTarget; // the active profile FollowActive last acted on

    private const string DefaultTarget = "";
    /// <summary>How far a pasted overlay lands from the original, in pixels on screen.</summary>
    private const double PasteOffset = 16;

    private readonly Dictionary<string, EditHistory<IReadOnlyList<InputOverlaySettings>>> _histories = [];
    private InputOverlaySettings? _copied;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    private InputOverlayItem? _selected;

    [ObservableProperty] private Option? _target;
    [ObservableProperty] private string _targetNote = "";

    /// <summary>False for a profile that uses the default overlays or none. There's nothing to edit then.</summary>
    [ObservableProperty] private bool _hasOwnList = true;

    [ObservableProperty] private bool _isPicking;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private OverlayKind _kind;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _warning = "";
    /// <summary>Why the last shortcut or button did nothing. Gone with the next change.</summary>
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private IReadOnlyList<Option> _controllers = [AnyController];
    [ObservableProperty] private IReadOnlyList<OverlayPresetRow> _presets = [];

    private static readonly Option AnyController = new("The one you used last", "");

    public InputOverlaysViewModel(AppServices services)
    {
        _services = services;
        _liveTimer.Tick += (_, _) => _ = SendAsync();
        _saveTimer.Tick += (_, _) => _ = SaveAsync();
        services.Engine.StateChanged += () => Formatting.OnUi(UpdateState);
        services.SettingsChanged += () => Formatting.OnUi(OnSettingsChanged);
        _ = LoadAsync();
    }

    /// <summary>Bottom one first, in the order the engine draws them.</summary>
    public ObservableCollection<InputOverlayItem> Items { get; } = [];
    /// <summary>The default settings, then every game profile.</summary>
    public ObservableCollection<Option> Targets { get; } = [];
    public bool HasProfiles => _services.Profiles.Count > 0;
    public bool IsProfile => _targetId != DefaultTarget;
    public bool HasSelection => Selected is not null;
    public bool HasItems => Items.Count > 0;
    public bool CanAdd => HasOwnList && Items.Count < PluginSettings.MaxInputOverlays;
    public string AddToolTip => CanAdd ? "Pick a preset to show in your clips" : LimitText;
    private static string LimitText => $"You can use up to {PluginSettings.MaxInputOverlays} overlays at once.";

    private EditHistory<IReadOnlyList<InputOverlaySettings>>? History => HasOwnList ? _histories.GetValueOrDefault(_targetId) : null;
    public string UndoToolTip => History?.UndoLabel is { } label ? $"Undo {label} (Ctrl+Z)" : "Undo (Ctrl+Z)";
    public string RedoToolTip => History?.RedoLabel is { } label ? $"Redo {label} (Ctrl+Y)" : "Redo (Ctrl+Y)";
    public bool AllLocked => Items.Count > 0 && Items.All(i => i.Locked);
    public string LockAllGlyph => AllLocked ? "\uE72E" : "\uE785";
    public string LockAllToolTip => AllLocked ? "Unlock all overlays" : "Lock all overlays in place";

    /// <summary>
    /// The engine draws the overlays in use into the picture. While another list is edited they'd show through it,
    /// so the preview leaves them out (recordings don't). A profile on Default shows the default ones: they are what it uses.
    /// </summary>
    public bool ShowsRecordedOverlays => IsInUse || (IsProfile && Mode == ProfileOverlays.Default && InUseId == DefaultTarget);

    /// <summary>Which overlays the profile being set up uses. The default settings always have their own.</summary>
    public ProfileOverlays Mode
    {
        get => FindProfile(_targetId) is { } profile ? ProfileOverlayChoice.Of(profile.Overrides) : ProfileOverlays.Own;
        set => _ = SetModeAsync(value);
    }

    /// <summary>Called by the view with the size of the picture on screen.</summary>
    public void SetPictureSize(double width, double height)
    {
        (_pictureWidth, _pictureHeight) = (width, height);
        foreach (var item in Items)
            item.SetPictureSize(width, height);
    }

    /// <summary>Writes a pending change right away, when the page is left.</summary>
    public void Flush()
    {
        IsPicking = false;
        if (_saveTimer.IsEnabled)
            _ = SaveAsync();
    }

    private async Task LoadAsync()
    {
        await _services.OverlayPresetsLoaded;
        ShowInUse();
    }

    /// <summary>Called when the page opens: shows the settings or the game profile in use right now.</summary>
    public void ShowInUse()
    {
        _followedId = ActiveId;
        Edit(ActiveId);
    }

    /// <summary>
    /// Moves along when ClipForge switches to or from a game's profile, unless the user picked another list to work on.
    /// Waits while something is being changed; the save that ends it comes back here.
    /// </summary>
    /// <returns>True if another list is shown now.</returns>
    private bool FollowActive()
    {
        if (ActiveId == _followedId || _saveTimer.IsEnabled || IsPicking)
            return false;
        var wasFollowing = _targetId == _followedId;
        _followedId = ActiveId;
        if (!wasFollowing || _targetId == ActiveId)
            return false;
        Edit(ActiveId);
        return true;
    }

    /// <summary>Shows the overlays of a game profile, or the default ones for "".</summary>
    public void Edit(string profileId)
    {
        if (!_services.OverlayPresetsLoaded.IsCompleted)
            return; // LoadAsync shows the list in use in a moment
        Flush(); // a change that's still waiting belongs to the list shown until now
        _targetId = FindProfile(profileId) is null ? DefaultTarget : profileId;
        Selected = null;
        Rebuild();
    }

    /// <summary>Where the engine's overlays come from: the active profile if it has its own, else the defaults.</summary>
    private string InUseId => _services.ActiveProfile is { } profile && ProfileOverlayChoice.Of(profile.Overrides) != ProfileOverlays.Default ? profile.Id : DefaultTarget;
    private bool IsInUse => _targetId == InUseId;
    private string ActiveId => _services.ActiveProfile?.Id ?? DefaultTarget;
    private GameProfile? FindProfile(string id) => _services.Profiles.FirstOrDefault(p => p.Id == id);

    /// <summary>The saved overlays of the list being edited. Null when a profile doesn't use its own.</summary>
    private IReadOnlyList<InputOverlaySettings>? Saved =>
        !IsProfile ? _services.GlobalSettings.Plugins.InputOverlays
        : Mode == ProfileOverlays.Own ? FindProfile(_targetId)?.Overrides.InputOverlays ?? []
        : null;

    private void RefreshTargets()
    {
        var active = ActiveId;
        string Label(string name, string id) => id == active ? name + " (in use)" : name;
        var options = new List<Option> { new(Label("Default settings", DefaultTarget), DefaultTarget) };
        options.AddRange(_services.Profiles.Select(p => new Option(Label(p.Name, p.Id), p.Id)));
        _syncingTargets = true;
        try
        {
            if (!options.SequenceEqual(Targets))
            {
                Targets.Clear();
                foreach (var option in options)
                    Targets.Add(option);
            }
            Target = Targets.First(o => o.Value == _targetId);
        }
        finally
        {
            _syncingTargets = false;
        }
        OnPropertyChanged(nameof(HasProfiles));
    }

    partial void OnTargetChanged(Option? value)
    {
        if (!_syncingTargets && value is not null && value.Value != _targetId)
            Edit(value.Value);
    }

    private void Rebuild()
    {
        RefreshTargets();
        var saved = Saved;
        HasOwnList = saved is not null;
        var selectedId = Selected?.Settings.Id;
        Items.Clear();
        foreach (var settings in saved ?? [])
            Items.Add(NewItem(settings));
        Selected = Items.FirstOrDefault(i => i.Settings.Id == selectedId);
        if (saved is not null)
        {
            if (!_histories.TryGetValue(_targetId, out var history))
                _histories[_targetId] = new EditHistory<IReadOnlyList<InputOverlaySettings>>(saved);
            else if (!history.Current.SequenceEqual(saved))
                history.Reset(saved);
        }
        Notice = "";
        OnItemsChanged();
    }

    private InputOverlayItem NewItem(InputOverlaySettings settings)
    {
        var item = new InputOverlayItem(settings, _services.OverlayPresets.Find(settings.Preset));
        item.SetPictureSize(_pictureWidth, _pictureHeight);
        item.Changed += (changed, what) => Record(what, what + changed.Settings.Id);
        return item;
    }

    /// <summary>Adds the list as it is now to the history, and saves it in a moment.</summary>
    /// <param name="mergeKey">Changes in a row with the same key are one undo step, until <see cref="SaveAsync"/> or a new drag ends it.</param>
    private void Record(string what, string? mergeKey = null)
    {
        Notice = "";
        // Equal while a new overlay is still being placed and isn't in the list yet.
        if (History is { } history && !history.Current.SequenceEqual(Current()))
            history.Do(what, Current(), mergeKey);
        QueueSave();
    }

    /// <summary>The next change is a step of its own. Called when a drag begins.</summary>
    public void BeginChange() => History?.EndMerge();

    private List<InputOverlaySettings> Current() => Items.Select(i => i.Settings).ToList();

    // Settings can change elsewhere too (a restored backup, a deleted or renamed profile). Our own saves come
    // back equal and change nothing.
    private void OnSettingsChanged()
    {
        if (!_services.OverlayPresetsLoaded.IsCompleted)
            return;
        if (IsProfile && FindProfile(_targetId) is null)
        {
            _saveTimer.Stop(); // the profile was deleted, and its overlays with it
            Edit(DefaultTarget);
            return;
        }
        if (FollowActive())
            return;
        RefreshTargets();
        if (!_saveTimer.IsEnabled && ((Saved is not null) != HasOwnList || !(Saved ?? []).SequenceEqual(Current())))
            Rebuild();
        UpdateState();
    }

    private void OnItemsChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CanAdd));
        OnPropertyChanged(nameof(AddToolTip));
        OnPropertyChanged(nameof(IsProfile));
        OnPropertyChanged(nameof(Mode));
        StartAddingCommand.NotifyCanExecuteChanged();
        UpdateState();
    }

    private void QueueSave()
    {
        UpdateState();
        _liveTimer.Start();
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private async Task SendAsync()
    {
        _liveTimer.Stop();
        if (!IsInUse)
            return;
        try
        {
            ShowFailures(await _services.ApplyInputOverlaysAsync(_services.Settings.Plugins with { InputOverlays = Current() }));
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException)
        {
            // The engine is restarting. It gets the latest overlays when it's back.
        }
    }

    private async Task SaveAsync()
    {
        _saveTimer.Stop();
        _liveTimer.Stop();
        // A pause ends the undo step, unless the mouse is still holding an overlay or a slider.
        if (Mouse.LeftButton == MouseButtonState.Released)
            BeginChange();
        if (!HasOwnList)
            return;
        var overlays = Current();
        await StoreAsync(global => global with { Plugins = global.Plugins with { InputOverlays = overlays } }, o => o with { InputOverlays = overlays });
    }

    /// <summary>
    /// Saves to the list being edited. Everything up to the write happens before the first await, so the caller may
    /// switch to another list right after.
    /// </summary>
    private async Task StoreAsync(Func<AppSettings, AppSettings> changeDefaults, Func<ProfileOverrides, ProfileOverrides> changeProfile)
    {
        try
        {
            if (!IsProfile)
            {
                await _services.UpdateSettingsAsync(changeDefaults(_services.GlobalSettings));
            }
            else if (FindProfile(_targetId) is { } profile)
            {
                await _services.SaveProfileAsync(profile with { Overrides = changeProfile(profile.Overrides) });
            }
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException)
        {
            // Saved, but the engine is restarting. Same as above.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Warning = "Your overlay changes couldn't be saved: " + ex.Message;
        }
    }

    private void ShowFailures(IReadOnlyList<string> failed)
    {
        foreach (var item in Items.Where(i => failed.Contains(i.Settings.Id)))
            item.Problem = "This preset's image couldn't be opened.";
    }

    /// <summary>Works out which overlays the engine is drawing right now, and what the user should know about it.</summary>
    private void UpdateState()
    {
        var engine = _services.Engine;
        var source = _services.Settings.Capture.Source;
        var gameShown = engine.State == EngineState.Ready && engine.CaptureTarget?.Kind is "game" or "window";
        var inUse = IsInUse;
        foreach (var item in Items)
            item.IsLive = inUse && engine.State == EngineState.Ready && item.Enabled && item.Problem.Length == 0 && (gameShown || item.Show == InputOverlayShow.Always);

        TargetNote = DescribeTarget(inUse);
        (Warning, Note) = Describe(inUse, gameShown, source == CaptureSource.Monitor);

        OnPropertyChanged(nameof(ShowsRecordedOverlays));
        OnPropertyChanged(nameof(AllLocked));
        OnPropertyChanged(nameof(LockAllGlyph));
        OnPropertyChanged(nameof(LockAllToolTip));
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        PasteCommand.NotifyCanExecuteChanged();
    }

    // Covers every overlay that's on. What ends up in clips doesn't depend on which one is selected.
    private (string Warning, string Note) Describe(bool inUse, bool gameShown, bool recordsMonitor)
    {
        var shown = Items.Where(i => i.Enabled).ToList();
        if (shown.Any(i => i.Show == InputOverlayShow.Always && i.UsesKeyboard))
            return ("Everything you type on this PC will be visible in your clips, including passwords.", "");
        var inGames = shown.Where(i => i.Show == InputOverlayShow.InGames).ToList();
        if (inGames.Count == 0)
            return ("", "");
        if (recordsMonitor)
            return ("You're recording your whole monitor, so ClipForge can't tell when you're in a game and won't show overlays set to Only in games. Choose Always to show them.", "");
        if (!inUse)
            return ("", ""); // TargetNote already says when this list is used
        if (!gameShown)
            return ("", inGames.Count == 1
                ? "Your clips will show this overlay once you start a game. Until then, this is how it will look."
                : "Your clips will show these overlays once you start a game. Until then, this is how they'll look.");
        return ("", inGames.Any(i => i.UsesKeyboard) ? "Anything you type in the game, like chat, will be visible too." : "");
    }

    private string DescribeTarget(bool inUse)
    {
        if (IsProfile && Mode == ProfileOverlays.None)
            return "Clips of this game won't show any overlays. If you set some up for it, they're kept.";
        if (IsProfile && Mode == ProfileOverlays.Default)
            return "This profile uses your default overlays.";
        if (IsProfile && inUse)
            return HasItems ? "" : "No overlays are shown while this profile is in use.";
        if (IsProfile)
            return HasItems ? "Your clips show these overlays while this profile is in use." : "No overlays will be shown while this profile is in use.";
        return inUse ? "" : $"The {_services.ActiveProfile!.Name} profile is in use and doesn't use the default overlays, so these aren't in your clips right now.";
    }

    /// <summary>Switches a profile between the default overlays, its own (first a copy of the default ones) and none. Nothing is lost.</summary>
    public async Task SetModeAsync(ProfileOverlays mode)
    {
        if (!IsProfile || mode == Mode)
            return;
        if (_saveTimer.IsEnabled)
            await SaveAsync();
        await StoreAsync(global => global, o => ProfileOverlayChoice.With(o, mode, _services.GlobalSettings.Plugins.InputOverlays));
        Selected = null;
        Rebuild();
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        if (History?.Undo() == true)
            ShowHistory();
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (History?.Redo() == true)
            ShowHistory();
    }

    private bool CanUndo => History?.CanUndo == true;
    private bool CanRedo => History?.CanRedo == true;

    /// <summary>Makes the items match the history. Keeps the ones that are still there, and with them the selection and focus.</summary>
    private void ShowHistory()
    {
        IsPicking = false;
        Notice = "";
        var wanted = History!.Current;
        InputOverlayItem? returned = null;
        foreach (var gone in Items.Where(i => wanted.All(w => w.Id != i.Settings.Id)).ToList())
        {
            if (Selected == gone)
                Selected = null;
            Items.Remove(gone);
        }
        for (var index = 0; index < wanted.Count; index++)
        {
            var settings = wanted[index];
            var at = Items.ToList().FindIndex(i => i.Settings.Id == settings.Id);
            if (at < 0)
                Items.Insert(index, returned = NewItem(settings));
            else if (at != index)
                Items.Move(at, index);
            if (Items[index].Settings != settings)
                Items[index].Restore(settings, _services.OverlayPresets.Find(settings.Preset));
        }
        if (returned is not null)
            Selected = returned;
        OnItemsChanged();
        QueueSave();
    }

    // The commands below act on the selected overlay. They're in the shortcuts and the right-click menu.

    [RelayCommand]
    private void Copy()
    {
        if (Selected is { } selected)
            _copied = selected.Settings;
        PasteCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void Cut()
    {
        Copy();
        RemoveSelected();
    }

    /// <summary>The copy isn't tied to a list, so an overlay can be copied from one game profile to another.</summary>
    [RelayCommand(CanExecute = nameof(CanPaste))]
    private void Paste() => AddCopy(_copied, "pasting");

    private bool CanPaste => _copied is not null;

    [RelayCommand]
    private void Duplicate() => AddCopy(Selected?.Settings, "duplicating");

    private void AddCopy(InputOverlaySettings? source, string what)
    {
        if (source is null)
            return;
        if (!CanAdd)
        {
            Notice = HasOwnList ? LimitText : "Choose Its own above to add overlays to this profile.";
            return;
        }
        var item = NewItem(source with { Id = Guid.NewGuid().ToString("N"), Locked = false });
        // Beside the original, toward the middle so it can't be pushed back on top of it at the edge.
        var direction = (X: source.CenterX < 0.5 ? 1 : -1, Y: source.CenterY < 0.5 ? 1 : -1);
        while (_pictureWidth > 0 && _pictureHeight > 0 && Items.Any(i => i.Settings.CenterX == item.Settings.CenterX && i.Settings.CenterY == item.Settings.CenterY))
        {
            item.Restore(item.Settings with
            {
                CenterX = item.Settings.CenterX + direction.X * PasteOffset / _pictureWidth,
                CenterY = item.Settings.CenterY + direction.Y * PasteOffset / _pictureHeight,
            }, item.Preset);
        }
        Items.Add(item);
        Selected = item;
        OnItemsChanged();
        Record(what);
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (Selected is not { } selected)
            return;
        if (selected.Locked)
            Notice = LockedText;
        else
            Remove(selected);
    }

    private const string LockedText = "This overlay is locked. Press Ctrl+L to unlock it.";

    /// <summary>Says why nothing moves when someone drags or nudges a locked overlay.</summary>
    public void TellLocked() => Notice = LockedText;

    [RelayCommand]
    private void ToggleLock(InputOverlayItem? item)
    {
        if ((item ?? Selected) is { } target)
            target.Locked = !target.Locked;
    }

    [RelayCommand]
    private void ToggleLockAll()
    {
        var locked = !AllLocked;
        BeginChange();
        foreach (var item in Items)
            item.Restore(item.Settings with { Locked = locked }, item.Preset);
        Record(locked ? "locking all" : "unlocking all");
    }

    [RelayCommand]
    private void ToggleShown()
    {
        if (Selected is { } selected)
            selected.Enabled = !selected.Enabled;
    }

    [RelayCommand]
    private void Deselect() => Selected = null;

    /// <summary>The overlays under a point on the picture, topmost first.</summary>
    public IReadOnlyList<InputOverlayItem> ItemsAt(double x, double y) =>
        Items.Where(i => i.Contains(x, y)).OrderByDescending(i => i.BoxOrder).ThenByDescending(Items.IndexOf).ToList();

    partial void OnSelectedChanged(InputOverlayItem? oldValue, InputOverlayItem? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
            newValue.IsSelected = true;
        Notice = "";
        UpdateState();
        if (newValue?.UsesGamepad == true)
            _ = RefreshControllersAsync();
    }

    /// <summary>The engine only looks for controllers while an overlay that shows one is on.</summary>
    [RelayCommand]
    private async Task RefreshControllersAsync()
    {
        var names = new List<string>();
        try
        {
            var reply = await _services.Engine.SendAsync("listGamepads", new JsonObject { ["padMode"] = EngineCommands.PadMode(Selected?.ControllerMode ?? ControllerInputMode.Automatic) });
            names.AddRange(reply["gamepads"]?.AsArray().Select(g => g?["name"]?.GetValue<string>() ?? "").Where(n => n.Length > 0) ?? []);
        }
        catch (Exception ex) when (ex is EngineCommandException or TimeoutException)
        {
            // Not running: only the saved choice is listed.
        }
        // The chosen controller stays in the list while it's unplugged.
        if (Selected?.Controller is { Length: > 0 } chosen)
            names.Add(chosen);
        var options = new List<Option> { AnyController };
        options.AddRange(names.Distinct().Select(n => new Option(n, n)));
        if (options.SequenceEqual(Controllers))
            return;
        Controllers = options;
        Selected?.ReselectController();
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void StartAdding() => OpenPicker(replacesSelected: false);

    [RelayCommand]
    private void StartChanging() => OpenPicker(replacesSelected: true);

    [RelayCommand]
    private void CancelPicking()
    {
        IsPicking = false;
        FollowActive(); // it waited for this
    }

    private void OpenPicker(bool replacesSelected)
    {
        _replacesSelected = replacesSelected;
        if (_rows.Count != _services.OverlayPresets.All.Count)
            BuildRows();
        IsPicking = true;
    }

    private void BuildRows()
    {
        _rows = _services.OverlayPresets.All.Select(p => new OverlayPresetRow(p)).ToList();
        Filter();
        var rows = _rows;
        _ = Task.Run(() =>
        {
            foreach (var row in rows)
            {
                var picture = OverlayPictures.Get(row.Preset, row.Preset.Images[0]);
                Formatting.OnUi(() => row.Picture = picture);
            }
        });
    }

    partial void OnSearchChanged(string value) => Filter();
    partial void OnKindChanged(OverlayKind value) => Filter();

    private void Filter()
    {
        var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Presets = _rows.Where(row => Kind switch
        {
            OverlayKind.Keyboard => row.Preset.Layout.UsesKeyboard,
            OverlayKind.Mouse => row.Preset.Layout.UsesMouse,
            OverlayKind.Controller => row.Preset.Layout.UsesGamepad,
            _ => true,
        } && words.All(w => row.Name.Contains(w, StringComparison.CurrentCultureIgnoreCase))).ToList();
    }

    [RelayCommand]
    private void Pick(OverlayPresetRow? row)
    {
        if (row is not null)
            Use(row.Preset);
    }

    private void Use(InputOverlayPreset preset)
    {
        IsPicking = false;
        if (_replacesSelected && Selected is { } selected)
        {
            BeginChange();
            selected.ChangePreset(preset);
        }
        else
        {
            var item = NewItem(new InputOverlaySettings { Id = Guid.NewGuid().ToString("N"), Preset = preset.Id });
            // Every new overlay starts in another corner, so the second one doesn't cover the first.
            item.SnapTo(Items.Count % 2 == 0 ? -1 : 1, Items.Count < 2 ? 1 : -1);
            Items.Add(item);
            Selected = item;
            OnItemsChanged();
            Record("adding");
        }
    }

    [RelayCommand]
    private void AddOwnPreset()
    {
        var layout = new Microsoft.Win32.OpenFileDialog { Title = "Pick the preset's layout file", Filter = "Input Overlay layout (*.json)|*.json" };
        if (layout.ShowDialog() != true)
            return;
        var image = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Pick the image that goes with it",
            Filter = "PNG image (*.png)|*.png",
            InitialDirectory = Path.GetDirectoryName(layout.FileName),
        };
        if (image.ShowDialog() != true)
            return;
        try
        {
            var preset = _services.OverlayPresets.Add(layout.FileName, image.FileName);
            BuildRows();
            Use(preset);
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            Dialogs.Tell("Couldn't add that preset", ex.Message);
        }
    }

    [RelayCommand]
    private void Remove(InputOverlayItem? item)
    {
        if (item is null)
            return;
        if (Selected == item)
            Selected = null; // not the next one, or pressing Del twice would remove that too
        Items.Remove(item);
        OnItemsChanged();
        Record("removing");
    }

    /// <summary>"column,row" of the nine position buttons, each -1, 0 or 1.</summary>
    [RelayCommand]
    private void Snap(string place)
    {
        var parts = place.Split(',');
        Selected?.SnapTo(int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture), int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture));
    }
}
