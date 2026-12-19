using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using ClipForge.App.Services;
using ClipForge.Core.Engine;
using ClipForge.Core.Hotkeys;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>One profile in the list on the left of the Profiles page.</summary>
public sealed record ProfileRow(GameProfile Profile, string Title, string Detail);

/// <summary>
/// One overridable setting on the Profiles page, shown as a drop-down whose
/// first entry is "Default (…)": picking it removes the override.
/// </summary>
/// <remarks>
/// Values are strings so every setting can share one row type and one
/// template. <see cref="Read"/> and <see cref="Write"/> convert between the
/// row's value and the profile's <see cref="ProfileOverrides"/>; "" is always
/// "same as default".
/// </remarks>
public sealed partial class ProfileSettingRow : ObservableObject
{
    private readonly Func<AppSettings, string> _describeDefault;
    private readonly IReadOnlyList<Option> _choices;

    /// <summary>The value of the "Custom" choice on a row with a spot of its own; <see cref="Value"/> adds the spot.</summary>
    public const string CustomSpot = "custom";

    private readonly Func<AppSettings, (double X, double Y)>? _spotOf;
    private bool _loading;

    public ProfileSettingRow(string group, string label, Func<AppSettings, string> describeDefault, IReadOnlyList<Option> choices,
        Func<ProfileOverrides, string> read, Func<ProfileOverrides, string, ProfileOverrides> write, string hint = "",
        Func<AppSettings, (double X, double Y)>? spotOf = null)
    {
        _spotOf = spotOf;
        Group = group;
        Label = label;
        Hint = hint;
        _describeDefault = describeDefault;
        _choices = choices;
        Read = read;
        Write = write;
    }

    public string Group { get; }
    public string Label { get; }
    public string Hint { get; }
    /// <summary>True for the first row of a group, which shows the group title above it.</summary>
    public bool StartsGroup { get; set; }
    public Func<ProfileOverrides, string> Read { get; }
    public Func<ProfileOverrides, string, ProfileOverrides> Write { get; }
    public ObservableCollection<Option> Options { get; } = [];
    [ObservableProperty] private Option? _selected;

    public event Action? Changed;

    // Across and down, in percent of the screen, for the "Custom" choice.
    [ObservableProperty] private double _spotAcross;
    [ObservableProperty] private double _spotDown;

    /// <summary>True when "Custom" is picked, which shows the Across and Down sliders.</summary>
    public bool IsCustomSpot => _spotOf is not null && Selected?.Value == CustomSpot;

    partial void OnSelectedChanged(Option? value)
    {
        OnPropertyChanged(nameof(IsCustomSpot));
        if (!_loading)
            Changed?.Invoke();
    }

    partial void OnSpotAcrossChanged(double value) => SpotChanged();
    partial void OnSpotDownChanged(double value) => SpotChanged();

    private void SpotChanged()
    {
        if (!_loading && IsCustomSpot)
            Changed?.Invoke();
    }

    /// <summary>"custom:0.3,0.7": a spot of the row's own, 0 to 1 across and down.</summary>
    public static string SpotValue(double x, double y) =>
        FormattableString.Invariant($"{CustomSpot}:{Math.Round(x, 3)},{Math.Round(y, 3)}");

    public static bool TryParseSpot(string value, out double x, out double y)
    {
        x = y = 0;
        if (!value.StartsWith(CustomSpot + ":", StringComparison.Ordinal))
            return false;
        var parts = value[(CustomSpot.Length + 1)..].Split(',');
        return parts.Length == 2
            && double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out x)
            && double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out y);
    }

    /// <summary>Rebuilds the options for <paramref name="defaults"/> and selects <paramref name="value"/>.</summary>
    public void Load(AppSettings defaults, string value, IEnumerable<Option>? extraChoices = null)
    {
        _loading = true;
        try { LoadChoices(defaults, value, extraChoices); }
        finally { _loading = false; }
        Changed?.Invoke();
    }

    private void LoadChoices(AppSettings defaults, string value, IEnumerable<Option>? extraChoices)
    {
        if (_spotOf is not null)
        {
            // A spot of its own picks "Custom" and sets the sliders; otherwise they start where the overlay is now.
            var (x, y) = TryParseSpot(value, out var px, out var py) ? (px, py) : _spotOf(defaults);
            SpotAcross = Math.Round(Math.Clamp(x, 0, 1) * 100);
            SpotDown = Math.Round(Math.Clamp(y, 0, 1) * 100);
            if (value.StartsWith(CustomSpot + ":", StringComparison.Ordinal))
                value = CustomSpot;
        }
        Options.Clear();
        Options.Add(new Option($"Default ({_describeDefault(defaults)})", ""));
        foreach (var choice in extraChoices ?? _choices)
            Options.Add(choice);
        // A value from a hand-edited or imported file that isn't in the list
        // still shows, so loading and saving never drops it.
        if (value.Length > 0 && Options.All(o => o.Value != value))
            Options.Add(new Option(value, value));
        Selected = Options.First(o => o.Value == value);
    }

    public string Value => IsCustomSpot ? SpotValue(SpotAcross / 100, SpotDown / 100) : Selected?.Value ?? "";
}

/// <summary>
/// Profiles page: per-game settings that switch on when that game is
/// detected. Edits a working copy of the selected profile; nothing changes
/// until Save.
/// </summary>
public sealed partial class ProfilesViewModel : ObservableObject, IUnsavedChanges
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    private readonly AppServices _services;
    private bool _loading;
    /// <summary>The selected row is being replaced, but the form on the right stays as it is.</summary>
    private bool _keepForm;
    private IReadOnlyList<Option> _micDevices = [];
    private IReadOnlyList<Option> _appWindows = [];

    [ObservableProperty] private ProfileRow? _selected;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string? _selectedExecutable;
    [ObservableProperty] private string _saveHotkey = "";
    [ObservableProperty] private string _libraryRoot = "";
    [ObservableProperty] private ProfileOverlays _overlayChoice;
    [ObservableProperty] private bool _hasUnsavedChanges;
    [ObservableProperty] private string _message = "";

    public ObservableCollection<ProfileRow> Profiles { get; } = [];
    public ObservableCollection<Option> GraceOptions { get; } = [];
    [ObservableProperty] private Option? _selectedGrace;
    private bool _syncingGrace;
    public ObservableCollection<string> Executables { get; } = [];
    public ObservableCollection<Option> RunningApps { get; } = [];
    public IReadOnlyList<ProfileSettingRow> Rows { get; }

    public ProfilesViewModel(AppServices services)
    {
        _services = services;
        Rows = BuildRows();
        string? lastGroup = null;
        foreach (var row in Rows)
        {
            row.StartsGroup = row.Group != lastGroup;
            lastGroup = row.Group;
            row.Changed += MarkDirty;
            if (row.Group == "Overlay")
                row.Changed += PreviewOverlay;
        }
        Executables.CollectionChanged += (_, _) => MarkDirty();
        services.SettingsChanged += () => Formatting.OnUi(Refresh);
        Refresh();
    }

    /// <summary>Asks the shell to open the Plugins panel with this profile's overlays.</summary>
    public event Action<string>? InputOverlaysRequested;

    public bool HasSelection => Selected is not null;

    /// <summary>The overlays are edited on the Preview page, where you can see them on the picture.</summary>
    public string InputOverlaysText => OverlayChoice switch
    {
        ProfileOverlays.None => "Clips of this game show no overlays.",
        ProfileOverlays.Default => "Clips of this game show your default overlays.",
        _ => SavedOverrides().InputOverlays switch
        {
            null => "Starts with a copy of your default overlays.",
            { Count: 0 } => "None set up yet.",
            { Count: 1 } => "1 overlay set up for this game.",
            { Count: var count } => $"{count} overlays set up for this game.",
        },
    };

    partial void OnOverlayChoiceChanged(ProfileOverlays value)
    {
        OnPropertyChanged(nameof(InputOverlaysText));
        MarkDirty();
    }

    // Read fresh, not from the working copy: the Preview page saves overlays on its own while this page may hold unsaved changes.
    private ProfileOverrides SavedOverrides() =>
        _services.Profiles.FirstOrDefault(p => p.Id == Selected?.Profile.Id)?.Overrides ?? new ProfileOverrides();

    [RelayCommand]
    private async Task SetUpInputOverlays()
    {
        if (Selected is { } row && await UnsavedChanges.MayLeaveAsync(this))
            InputOverlaysRequested?.Invoke(row.Profile.Id);
    }

    string IUnsavedChanges.UnsavedText => $"You changed \"{Selected?.Profile.Name}\" and haven't saved it.";

    async Task<bool> IUnsavedChanges.SaveChangesAsync()
    {
        await Save();
        return !HasUnsavedChanges;
    }

    void IUnsavedChanges.DiscardChanges() => Revert();

    public bool HasProfiles => Profiles.Count > 0;
    public string SaveHotkeyHint => $"Leave empty to use {Shown(_services.GlobalSettings.Hotkeys.SaveReplay)}. Click, then press the keys you want.";
    public string LibraryRootText => LibraryRoot.Length > 0 ? LibraryRoot : $"Default ({_services.LibraryRootDefault})";

    /// <summary>What's in use right now, for the line under the page title.</summary>
    public string ActiveText => _services.GlobalSettings.General.ProfileChoice switch
    {
        GeneralSettings.NoProfile => "Profiles are turned off on Home, so your default settings are in use.",
        GeneralSettings.AutomaticProfile when _services.ActiveProfile is { } p => $"In use: {p.Name}" + (_services.ActiveProfileReason.Length > 0 ? $" (picked for {_services.ActiveProfileReason})." : "."),
        GeneralSettings.AutomaticProfile => "In use: your default settings. A profile switches on by itself when you play one of its games.",
        _ when _services.ActiveProfile is { } p => $"In use: {p.Name} (picked by hand on Home).",
        _ => "In use: your default settings.",
    };

    partial void OnSelectedChanged(ProfileRow? oldValue, ProfileRow? newValue)
    {
        if (!_keepForm && HasUnsavedChanges && oldValue is not null && newValue is not null && newValue.Profile.Id != oldValue.Profile.Id)
        {
            _ = AskAndSwitchAsync(oldValue, newValue.Profile.Id);
            return;
        }
        OnPropertyChanged(nameof(HasSelection));
        if (newValue is not null && !_keepForm)
            LoadProfile(newValue.Profile);
        OnPropertyChanged(nameof(InputOverlaysText));
    }

    /// <summary>Picking another profile in the list replaces the form, so ask about the edits in it first.</summary>
    private async Task AskAndSwitchAsync(ProfileRow edited, string nextId)
    {
        await System.Windows.Threading.Dispatcher.Yield(); // the list is still in the middle of changing its selection
        SelectKeepingForm(edited);
        if (await UnsavedChanges.MayLeaveAsync(this))
            Select(nextId);
    }

    private void SelectKeepingForm(ProfileRow? row)
    {
        _keepForm = true;
        try
        {
            Selected = row;
        }
        finally
        {
            _keepForm = false;
        }
    }

    partial void OnNameChanged(string value) => MarkDirty();

    // The grace period is a normal (default) setting, saved at once like
    // Home's profile picker; it isn't part of any one profile.
    partial void OnSelectedGraceChanged(Option? value)
    {
        if (_syncingGrace || value is null || !int.TryParse(value.Value, Invariant, out var seconds))
            return;
        var global = _services.GlobalSettings;
        if (seconds != global.General.ProfileExitGraceSeconds)
            _ = SaveGraceAsync(global with { General = global.General with { ProfileExitGraceSeconds = seconds } });
    }

    private async Task SaveGraceAsync(AppSettings next)
    {
        try
        {
            await _services.UpdateSettingsAsync(next);
        }
        catch (EngineCommandException ex)
        {
            Message = ex.Message;
        }
    }

    private void RefreshGrace()
    {
        _syncingGrace = true;
        try
        {
            var current = _services.GlobalSettings.General.ProfileExitGraceSeconds;
            GraceOptions.Clear();
            GraceOptions.Add(new Option("Right away", "0"));
            foreach (var seconds in GraceSteps)
                GraceOptions.Add(new Option("After " + ProfileSwitcher.GraceLabel(seconds), Num(seconds)));
            if (GraceOptions.All(o => o.Value != Num(current)))
                GraceOptions.Add(new Option("After " + ProfileSwitcher.GraceLabel(current), Num(current)));
            SelectedGrace = GraceOptions.First(o => o.Value == Num(current));
        }
        finally
        {
            _syncingGrace = false;
        }
    }
    partial void OnSaveHotkeyChanged(string value) => MarkDirty();

    partial void OnLibraryRootChanged(string value)
    {
        OnPropertyChanged(nameof(LibraryRootText));
        MarkDirty();
    }

    private void MarkDirty()
    {
        if (!_loading && Selected is not null)
            HasUnsavedChanges = Build() != Selected.Profile;
    }

    /// <summary>Called when the page is shown: fresh device lists and running apps.</summary>
    public async Task ActivateAsync()
    {
        RefreshRunningApps();
        if (_services.Engine.State != EngineState.Ready)
            return;
        try
        {
            _micDevices = await ListAsync("wasapi_input_capture", "device_id");
            _appWindows = await ListAsync("wasapi_process_output_capture", "window");
            if (Selected is not null && !HasUnsavedChanges)
                LoadProfile(Selected.Profile);
        }
        catch (EngineCommandException)
        {
            // The lists stay as they were; the drop-downs still show saved values.
        }
    }

    private void Refresh()
    {
        var selectedId = Selected?.Profile.Id;
        SelectKeepingForm(null); // the list would do the same when its rows go
        Profiles.Clear();
        foreach (var profile in _services.Profiles)
            Profiles.Add(new ProfileRow(profile, profile.Name, Detail(profile)));
        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(ActiveText));
        RefreshGrace();
        OnPropertyChanged(nameof(SaveHotkeyHint));
        OnPropertyChanged(nameof(LibraryRootText));
        OnPropertyChanged(nameof(InputOverlaysText));
        if (HasUnsavedChanges && Profiles.FirstOrDefault(p => p.Profile.Id == selectedId) is { } edited)
        {
            SelectKeepingForm(edited); // don't throw away edits because a switch happened in the background
            return;
        }
        // Re-selecting the same profile reloads the form, which is what we want
        // here: the list was rebuilt and nothing is unsaved.
        Selected = Profiles.FirstOrDefault(p => p.Profile.Id == selectedId) ?? Profiles.FirstOrDefault();
    }

    private string Detail(GameProfile profile)
    {
        var games = profile.Executables.Count == 0 ? "No games yet" : string.Join(", ", profile.Executables);
        var changes = ProfileResolver.Fields.Count(f => f.IsSet(profile.Overrides));
        var inUse = _services.ActiveProfile?.Id == profile.Id ? "In use · " : "";
        return $"{inUse}{games} · {(changes == 1 ? "1 change" : $"{changes} changes")}";
    }

    private void LoadProfile(GameProfile profile)
    {
        _loading = true;
        try
        {
            var defaults = _services.GlobalSettings;
            Name = profile.Name;
            Executables.Clear();
            foreach (var exe in profile.Executables)
                Executables.Add(exe);
            SaveHotkey = profile.Overrides.SaveHotkey ?? "";
            LibraryRoot = profile.Overrides.LibraryRoot ?? "";
            OverlayChoice = ProfileOverlayChoice.Of(profile.Overrides);
            foreach (var row in Rows)
            {
                // Device and app lists come from the engine, so they're filled here, not in BuildRows.
                var extra = row.Label switch
                {
                    "Mic device" => _micDevices,
                    "Separate app track" => [new Option("None", "none"), .. _appWindows],
                    _ => null,
                };
                row.Load(defaults, row.Read(profile.Overrides), extra);
            }
            HasUnsavedChanges = false;
            Message = "";
        }
        finally
        {
            _loading = false;
        }
        // A new form, Undo changes, Save, or leaving without saving: the overlay goes back to how it really is.
        _services.PreviewOverlay(null);
    }

    /// <summary>
    /// Shows the profile's overlay look on the real overlay while its rows are edited, before Save, so a Custom spot
    /// can be placed by eye. Nothing is saved; edits that end up as saved show the overlay as it really is.
    /// </summary>
    private void PreviewOverlay()
    {
        if (_loading || Selected is null)
            return;
        var profile = Build();
        _services.PreviewOverlay(profile.Overrides == Selected.Profile.Overrides
            ? null
            : ProfileResolver.Apply(_services.GlobalSettings, profile).Overlay);
    }

    /// <summary>The profile as the form shows it.</summary>
    private GameProfile Build()
    {
        var saved = SavedOverrides();
        var overrides = new ProfileOverrides
        {
            SaveHotkey = SaveHotkey.Trim().Length > 0 ? SaveHotkey.Trim() : null,
            LibraryRoot = LibraryRoot.Trim().Length > 0 ? LibraryRoot.Trim() : null,
            InputOverlays = saved.InputOverlays,
            OverlayChoice = saved.OverlayChoice,
        };
        overrides = ProfileOverlayChoice.With(overrides, OverlayChoice, _services.GlobalSettings.Plugins.InputOverlays);
        foreach (var row in Rows)
            overrides = row.Write(overrides, row.Value);
        return Selected!.Profile with { Name = Name.Trim(), Executables = Executables.ToList(), Overrides = overrides };
    }

    // ---- Commands ---------------------------------------------------------

    [RelayCommand]
    private async Task NewProfile()
    {
        if (!await UnsavedChanges.MayLeaveAsync(this))
            return;
        // Start from the game being played, if the capture hook knows it:
        // that's usually why someone opens this page.
        var hooked = _services.Engine.CaptureTarget is { Kind: "game", Executable.Length: > 0 } target ? target.Executable : null;
        var name = hooked is null ? "New profile" : GameDetector.NameFromExecutable(hooked);
        var profile = GameProfile.Create(UniqueName(name), hooked is null ? [] : [ProfileResolver.NormalizeExecutable(hooked)]);
        await _services.SaveProfileAsync(profile);
        Select(profile.Id);
        Message = hooked is null
            ? "Profile added. Add the game it's for, then pick what should change."
            : $"Profile added for {name}. Pick what should change while you play it.";
    }

    [RelayCommand]
    private async Task Save()
    {
        if (Selected is null)
            return;
        HotkeyGesture? saveGesture = null;
        if (SaveHotkey.Trim().Length > 0 && !HotkeyGesture.TryParse(SaveHotkey.Trim(), out saveGesture, out var error))
        {
            Message = "Save shortcut: " + error;
            return;
        }
        var profile = Build();
        var notes = new List<string>();
        if (saveGesture?.Warning is { } shortcutWarning)
            notes.Add(shortcutWarning);
        if (profile.Executables.Count == 0)
            notes.Add("It has no games yet, so it only switches on if you pick it on Home.");
        foreach (var exe in profile.Executables)
        {
            var other = _services.Profiles.FirstOrDefault(p => p.Id != profile.Id && ProfileResolver.Match([p], exe) is not null);
            if (other is not null)
                notes.Add($"{exe} is also in the {other.Name} profile. Whichever comes first alphabetically is used.");
        }
        try
        {
            notes.InsertRange(0, await _services.SaveProfileAsync(profile));
            HasUnsavedChanges = false;
            Select(profile.Id);
            Message = notes.Count == 0 ? "Saved." : "Saved. " + string.Join(" ", notes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't save the profile: " + ex.Message;
        }
        catch (EngineCommandException ex)
        {
            HasUnsavedChanges = false;
            Message = "The profile was saved, but the capture engine couldn't use it yet: " + ex.Message;
        }
    }

    [RelayCommand]
    private void Revert()
    {
        HasUnsavedChanges = false;
        Refresh(); // the saved profile may be newer than the copy this form started from
        if (Selected is not null)
            LoadProfile(Selected.Profile);
    }

    [RelayCommand]
    private async Task Delete()
    {
        if (Selected is null)
            return;
        var profile = Selected.Profile;
        if (!Dialogs.Confirm($"Delete the {profile.Name} profile?", "Clips you saved while it was in use stay where they are.", "Delete profile", destructive: true))
            return;
        try
        {
            HasUnsavedChanges = false;
            await _services.DeleteProfileAsync(profile);
            Message = $"Deleted {profile.Name}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't delete the profile: " + ex.Message;
        }
        catch (EngineCommandException ex)
        {
            Message = "Deleted, but the capture engine couldn't switch back to your defaults yet: " + ex.Message;
        }
    }

    [RelayCommand]
    private void Export()
    {
        if (Selected is null)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export profile",
            FileName = $"{string.Concat(Selected.Profile.Name.Split(Path.GetInvalidFileNameChars()))}.clipforge-profile.json",
            Filter = "ClipForge profile (*.json)|*.json",
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            ProfileStore.Export(Selected.Profile, dialog.FileName);
            Message = HasUnsavedChanges
                ? $"Exported the saved version to {Path.GetFileName(dialog.FileName)}. Your unsaved changes aren't in it."
                : $"Exported to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't export: " + ex.Message;
        }
    }

    [RelayCommand]
    private async Task Import()
    {
        if (!await UnsavedChanges.MayLeaveAsync(this))
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Import profile", Filter = "ClipForge profile (*.json)|*.json" };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            var (profile, notes) = ProfileStore.Import(dialog.FileName);
            profile = profile with { Name = UniqueName(profile.Name) };
            await _services.SaveProfileAsync(profile);
            Select(profile.Id);
            var folder = profile.Overrides.LibraryRoot is { } root ? $" It saves clips to {root}." : "";
            Message = $"Imported {profile.Name}.{folder}" + (notes.Count > 0 ? " " + string.Join(" ", notes) : "");
        }
        catch (InvalidDataException ex)
        {
            Message = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't read the file: " + ex.Message;
        }
    }

    [RelayCommand]
    private void BrowseExecutable()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Pick the game's .exe file", Filter = "Programs (*.exe)|*.exe" };
        if (dialog.ShowDialog() == true)
            AddExecutable(dialog.FileName);
    }

    [RelayCommand]
    private void RemoveExecutable(string? executable)
    {
        if (executable is not null)
            Executables.Remove(executable);
    }

    [RelayCommand]
    private void BrowseLibrary()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Choose where clips of this game are saved",
            InitialDirectory = LibraryRoot.Length > 0 ? LibraryRoot : _services.LibraryRootDefault,
        };
        if (dialog.ShowDialog() == true)
            LibraryRoot = dialog.FolderName;
    }

    [RelayCommand]
    private void UseDefaultLibrary() => LibraryRoot = "";

    [RelayCommand]
    private void RefreshRunningApps()
    {
        RunningApps.Clear();
        var own = Environment.ProcessId;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id == own || process.MainWindowHandle == IntPtr.Zero)
                        continue;
                    var exe = process.ProcessName + ".exe";
                    if (GameDetector.IsKnownNonGame(exe) || !seen.Add(exe) || exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var title = process.MainWindowTitle.Trim();
                    RunningApps.Add(new Option(title.Length > 0 ? $"{title}  ({exe})" : exe, exe));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // exited while listing, or protected
                }
            }
        }
        var sorted = RunningApps.OrderBy(o => o.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
        RunningApps.Clear();
        foreach (var option in sorted)
            RunningApps.Add(option);
    }

    [RelayCommand]
    private void AddRunningApp(string? executable)
    {
        if (executable is not null)
            AddExecutable(executable);
    }

    private void AddExecutable(string path)
    {
        var exe = ProfileResolver.NormalizeExecutable(path);
        if (Executables.Any(e => e.Equals(exe, StringComparison.OrdinalIgnoreCase)))
            return;
        if (Executables.Count >= GameProfile.MaxExecutables)
        {
            Message = $"A profile can have up to {GameProfile.MaxExecutables} games.";
            return;
        }
        Executables.Add(exe);
        // A brand-new profile named "New profile" takes the game's name.
        if (Name.StartsWith("New profile", StringComparison.Ordinal) && Executables.Count == 1)
            Name = UniqueName(GameDetector.NameFromExecutable(exe));
    }

    private void Select(string profileId)
    {
        Refresh();
        Selected = Profiles.FirstOrDefault(p => p.Profile.Id == profileId) ?? Selected;
    }

    private string UniqueName(string name)
    {
        var taken = _services.Profiles.Where(p => p.Id != Selected?.Profile.Id).Select(p => p.Name).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        if (!taken.Contains(name))
            return name;
        for (var n = 2; ; n++)
        {
            if (!taken.Contains($"{name} ({n})"))
                return $"{name} ({n})";
        }
    }

    private async Task<IReadOnlyList<Option>> ListAsync(string sourceType, string property)
    {
        var result = await _services.Engine.SendAsync("listOptions", new JsonObject { ["sourceType"] = sourceType, ["property"] = property });
        return (result["items"]?.AsArray() ?? [])
            .Select(item => (Name: item?["name"]?.GetValue<string>() ?? "", Value: item?["value"]?.GetValue<string>() ?? ""))
            .Where(i => i.Value.Length > 0 && i.Value != "default")
            .Select(i => new Option(i.Name.Length > 0 ? i.Name : i.Value, i.Value))
            .ToList();
    }

    private static string Shown(string hotkey) => hotkey.Length > 0 ? hotkey : "no shortcut";

    // ---- The rows ---------------------------------------------------------

    private static string Seconds(int s) => HomeViewModel.LengthLabel(s);
    private static string Percent(double v) => $"{Math.Round(v * 100)}%";
    private static string Num(double v) => v.ToString(Invariant);

    private static readonly double[] VolumeSteps = [0.0, 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0];
    private static readonly int[] ClipLengths = [15, 30, 60, 120, 180, 300];
    private static readonly int[] GraceSteps = [15, 30, 60, 120, 300];

    private static Option[] Volumes() => [.. VolumeSteps.Select(v => new Option(Percent(v), Num(v)))];

    private const double UsualOverlayScale = 1.35;
    private static readonly double[] OverlaySizeSteps = [0.6, 0.75, 1.0, 1.25, 1.5, 1.85];
    private static readonly double[] OverlayOpacitySteps = [0.3, 0.5, 0.7, 0.85, 1.0];
    // "" already means "not set" in these rows, so the theme's own color travels as this word.
    private const string ThemeColor = "theme";

    private static Option[] ColorOptions(IReadOnlyList<ColorChoice> choices) =>
        [.. choices.Select(c => new Option(c.Label, c.Hex.Length == 0 ? ThemeColor : c.Hex))];

    private static string ColorName(IReadOnlyList<ColorChoice> choices, string hex)
    {
        var choice = ColorChoice.Find(choices, hex);
        return choice.Label == "Custom" ? hex.ToUpperInvariant() : choice.Label.ToLowerInvariant();
    }

    private static string ColorValue(string? hex) => hex switch { null => "", "" => ThemeColor, _ => hex };
    private static string? ParseColor(string value) => value switch { "" => null, ThemeColor => "", _ => value };

    private static IReadOnlyList<ProfileSettingRow> BuildRows()
    {
        static T? ParseEnum<T>(string v) where T : struct, Enum => Enum.TryParse<T>(v, out var e) ? e : null;
        static int? ParseInt(string v) => int.TryParse(v, NumberStyles.Integer, Invariant, out var i) ? i : null;
        static double? ParseDouble(string v) => double.TryParse(v, NumberStyles.Float, Invariant, out var d) ? d : null;
        static bool? ParseOnOff(string v) => v switch { "on" => true, "off" => false, _ => null };
        static string OnOff(bool? b) => b switch { true => "on", false => "off", null => "" };

        string Corner(OverlayCorner c) => c switch
        {
            OverlayCorner.TopLeft => "Top left",
            OverlayCorner.TopRight => "Top right",
            OverlayCorner.BottomLeft => "Bottom left",
            _ => "Bottom right",
        };
        string Layout(string pattern) => pattern switch
        {
            "{game}\\{date}" => "Game, then date",
            "{game}" => "One folder per game",
            "{date}" => "One folder per day",
            "{date}\\{game}" => "Date, then game",
            _ => pattern,
        };
        string AppTrack(AppSettings s) => s.Audio.ApplicationWindowSpecs.Count switch
        {
            0 => "none",
            1 => AppName(s.Audio.ApplicationWindowSpecs[0]),
            var n => $"{n} apps",
        };

        return
        [
            new("Replay", "Clip length", s => Seconds(s.Replay.ClipSeconds),
                [.. ClipLengths.Select(v => new Option(Seconds(v), Num(v)))],
                o => o.ClipSeconds is { } v ? Num(v) : "", (o, v) => o with { ClipSeconds = ParseInt(v) }),

            new("Quality", "Resolution", s => $"{s.Video.OutputWidth} × {s.Video.OutputHeight}",
                [new("1280 × 720", "1280x720"), new("1920 × 1080", "1920x1080"), new("2560 × 1440", "2560x1440"), new("3840 × 2160", "3840x2160")],
                o => o.Resolution is { } r ? $"{r.Width}x{r.Height}" : "",
                (o, v) => o with { Resolution = v.Split('x') is [var w, var h] && ParseInt(w) is { } iw && ParseInt(h) is { } ih ? new VideoSize(iw, ih) : null }),
            new("Quality", "Frame rate", s => $"{s.Video.Fps} fps",
                [.. SettingsValidator.SupportedFps.Select(f => new Option($"{f} fps", Num(f)))],
                o => o.Fps is { } f ? Num(f) : "", (o, v) => o with { Fps = ParseInt(v) },
                "Higher frame rates use more of your graphics card."),
            new("Quality", "Quality", s => s.Encoder.QualityPreset.ToString(),
                [.. QualityPresets.Named.Select(q => new Option(q.ToString(), q.ToString()))],
                o => o.Quality?.ToString() ?? "", (o, v) => o with { Quality = ParseEnum<QualityPreset>(v) },
                "Higher quality makes bigger clips and uses more memory for replay."),

            new("Audio", "Microphone", s => s.Audio.Microphone.Enabled ? "recorded" : "not recorded",
                [new("Recorded", "on"), new("Not recorded", "off")],
                o => OnOff(o.MicrophoneEnabled), (o, v) => o with { MicrophoneEnabled = ParseOnOff(v) }),
            new("Audio", "Mic device", s => s.Audio.Microphone.DeviceId == "default" ? "Windows default" : "your usual mic",
                [], o => o.MicrophoneDevice ?? "", (o, v) => o with { MicrophoneDevice = v.Length > 0 ? v : null }),
            new("Audio", "Mic volume", s => Percent(s.Audio.Microphone.Volume), Volumes(),
                o => o.MicrophoneVolume is { } v ? Num(v) : "", (o, v) => o with { MicrophoneVolume = ParseDouble(v) }),
            new("Audio", "Game volume", s => Percent(s.Audio.Desktop.Volume), Volumes(),
                o => o.GameVolume is { } v ? Num(v) : "", (o, v) => o with { GameVolume = ParseDouble(v) }),
            new("Audio", "Separate app track", AppTrack, [],
                o => o.AppTracks switch { null => "", [] => "none", [var spec, ..] => spec },
                (o, v) => o with { AppTracks = v switch { "" => null, "none" => [], _ => [v] } },
                "Records one app, like Discord, on its own track so you can turn it down later."),

            new("Saving", "Folder layout", s => Layout(s.Storage.FolderPattern),
                [new("Game, then date", "{game}\\{date}"), new("One folder per game", "{game}"), new("One folder per day", "{date}"), new("Date, then game", "{date}\\{game}")],
                o => o.FolderPattern ?? "", (o, v) => o with { FolderPattern = v.Length > 0 ? v : null }),
            new("Saving", "Screenshots", s => s.Screenshots.Format.ToString().ToUpperInvariant(),
                [new("PNG", nameof(ScreenshotFormat.Png)), new("JPG", nameof(ScreenshotFormat.Jpg))],
                o => o.ScreenshotFormat?.ToString() ?? "", (o, v) => o with { ScreenshotFormat = ParseEnum<ScreenshotFormat>(v) }),

            new("Overlay", "Overlay", s => s.Overlay.Enabled ? "shown" : "hidden",
                [new("Shown", "on"), new("Hidden", "off")],
                o => OnOff(o.OverlayEnabled), (o, v) => o with { OverlayEnabled = ParseOnOff(v) }),
            new("Overlay", "Overlay position", s => s.Overlay.PositionX is null ? Corner(s.Overlay.Corner) : "Custom",
                [.. Enum.GetValues<OverlayCorner>().Select(c => new Option(Corner(c), c.ToString())), new("Custom", ProfileSettingRow.CustomSpot)],
                o => o.OverlayPositionX is { } x ? ProfileSettingRow.SpotValue(x, o.OverlayPositionY ?? 0.5) : o.OverlayCorner?.ToString() ?? "",
                (o, v) => ProfileSettingRow.TryParseSpot(v, out var x, out var y)
                    ? o with { OverlayCorner = null, OverlayPositionX = Math.Clamp(x, 0, 1), OverlayPositionY = Math.Clamp(y, 0, 1) }
                    : o with { OverlayCorner = ParseEnum<OverlayCorner>(v), OverlayPositionX = null, OverlayPositionY = null },
                spotOf: s => OverlayLayout.AnchorOf(s.Overlay)),
            // Same scale as the Size slider in Settings, where 100% is the usual size.
            new("Overlay", "Overlay size", s => $"{OverlayLayout.ScaleOf(s.Overlay) / UsualOverlayScale:P0}",
                [.. OverlaySizeSteps.Select(p => new Option($"{p:P0}", Num(Math.Round(p * UsualOverlayScale, 3))))],
                o => o.OverlayScale is { } v ? Num(v) : "", (o, v) => o with { OverlayScale = ParseDouble(v) }),
            new("Overlay", "Overlay background", s => $"{s.Overlay.Opacity:P0} solid",
                [.. OverlayOpacitySteps.Select(p => new Option($"{p:P0} solid", Num(p)))],
                o => o.OverlayOpacity is { } v ? Num(v) : "", (o, v) => o with { OverlayOpacity = ParseDouble(v) }),
            new("Overlay", "Overlay background color", s => ColorName(ColorChoice.Backgrounds, s.Overlay.BackgroundColor),
                ColorOptions(ColorChoice.Backgrounds),
                o => ColorValue(o.OverlayBackgroundColor), (o, v) => o with { OverlayBackgroundColor = ParseColor(v) }),
            new("Overlay", "Overlay text color", s => ColorName(ColorChoice.Texts, s.Overlay.TextColor),
                ColorOptions(ColorChoice.Texts),
                o => ColorValue(o.OverlayTextColor), (o, v) => o with { OverlayTextColor = ParseColor(v) }),
        ];
    }

    /// <summary>"Discord" from a window spec "title:class:Discord.exe".</summary>
    private static string AppName(string spec) =>
        GameDetector.NameFromExecutable(spec.Split(':')[^1].Replace("#3A", ":").Replace("#22", "#"));
}
