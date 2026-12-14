using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using ClipForge.App.Services;
using ClipForge.Core.Appearance;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using BuiltInThemes = ClipForge.Core.Appearance.Themes;

namespace ClipForge.App.ViewModels;

/// <summary>A theme's finished colors, for drawing things in a theme that isn't on. XAML reads <c>Look[Accent]</c>.</summary>
public sealed class ThemeLook(Theme theme)
{
    private readonly IReadOnlyDictionary<string, string> _colors = ThemePalette.Create(theme);

    public CornerRadius Corner { get; } = new(theme.Corners switch { ThemeCorners.Square => 0, ThemeCorners.Round => 12, _ => 6 });
    public CornerRadius SmallCorner { get; } = new(theme.Corners switch { ThemeCorners.Square => 0, ThemeCorners.Round => 5, _ => 4 });

    public Brush this[string token] => Frozen(_colors[token]);

    internal static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>One theme to pick.</summary>
public sealed class ThemeCard(Theme theme, bool isCurrent)
{
    public Theme Theme { get; } = theme;
    public string Name => Theme.Name;
    public bool IsCurrent { get; } = isCurrent;
    public ThemeLook Look { get; } = new(theme);
    public string AccessibleName => IsCurrent ? $"{Name}, in use" : $"Use the {Name} theme";
}

public sealed record ThemeCardGroup(string Name, IReadOnlyList<ThemeCard> Cards);

/// <summary>One of the four colors being edited: a hex code and three sliders that show the same color.</summary>
public sealed partial class ThemeColorPart(string label, string hint) : ObservableObject
{
    private bool _syncing;

    [ObservableProperty] private string _hex = "";
    [ObservableProperty] private double _hue;
    [ObservableProperty] private double _saturation;
    [ObservableProperty] private double _brightness;
    [ObservableProperty] private Brush _brush = Brushes.Black;

    public string Label { get; } = label;
    public string Hint { get; } = hint;
    public string BoxName => Label + " hex code";
    public bool IsValid { get; private set; } = true;

    /// <summary>The last color that was one, so a half-typed code doesn't blank the sample.</summary>
    public ThemeColor Color { get; private set; }

    public event Action? Changed;

    partial void OnHexChanged(string value)
    {
        IsValid = ThemeColor.TryParse(value, out var color);
        if (IsValid)
        {
            Color = color;
            Brush = ThemeLook.Frozen(color.ToHex());
            if (!_syncing)
            {
                _syncing = true;
                var (hue, saturation, brightness) = color.ToHsv();
                // A gray has no hue and black has no saturation. Leaving those sliders alone keeps them from jumping to 0.
                if (saturation > 0)
                    Hue = hue;
                if (brightness > 0)
                    Saturation = saturation * 100;
                Brightness = brightness * 100;
                _syncing = false;
            }
        }
        Changed?.Invoke();
    }

    partial void OnHueChanged(double value) => FromSliders();
    partial void OnSaturationChanged(double value) => FromSliders();
    partial void OnBrightnessChanged(double value) => FromSliders();

    private void FromSliders()
    {
        if (_syncing)
            return;
        _syncing = true;
        Hex = ThemeColor.FromHsv(Hue, Saturation / 100, Brightness / 100).ToHex();
        _syncing = false;
    }
}

/// <summary>
/// The themes in Settings, Appearance. Picking one saves and shows it right away, unlike the rest of the page: seeing
/// it is how you choose. Your own theme is edited on a sample, and the app changes when it's saved.
/// </summary>
public sealed partial class AppearanceViewModel : ObservableObject, IUnsavedChanges
{
    private readonly AppServices _services;
    private Theme? _start;
    private bool _loading;

    [ObservableProperty] private IReadOnlyList<ThemeCardGroup> _groups = [];
    [ObservableProperty] private bool _isEditing;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private ThemeColorPart _selectedPart;
    [ObservableProperty] private ThemeCorners _corners;
    [ObservableProperty] private ThemeLook _sample;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private string _problem = "";

    public AppearanceViewModel(AppServices services)
    {
        _services = services;
        Parts =
        [
            new("Background", "Behind everything. A light one makes the whole theme light."),
            new("Primary", "Main buttons, what's selected, and the outline that follows the keyboard."),
            new("Secondary", "Sliders, progress bars and check boxes."),
            new("Tertiary", "The current page in the menu, and small notes."),
        ];
        foreach (var part in Parts)
            part.Changed += ShowSample;
        _selectedPart = Parts[1];
        _sample = new ThemeLook(Saved.Current);
        ShowThemes();
        services.SettingsChanged += () => Formatting.OnUi(ShowThemes);
    }

    private AppearanceSettings Saved => _services.GlobalSettings.Appearance;

    public IReadOnlyList<ThemeColorPart> Parts { get; }
    /// <summary>The theme in use is one of the user's own.</summary>
    public bool IsCustom => Saved.CustomThemes.Any(t => t.Id == Saved.Current.Id);
    public bool CanAdd => Saved.CustomThemes.Count < AppearanceSettings.MaxCustomThemes;
    public string AddToolTip => CanAdd
        ? $"Starts with the colors of {Saved.Current.Name}"
        : $"You can have {AppearanceSettings.MaxCustomThemes} themes of your own. Delete one to make another.";
    /// <summary>The theme being edited was saved before.</summary>
    public bool IsExisting => _start is { } start && Saved.CustomThemes.Any(t => t.Id == start.Id);

    /// <summary>Picking a theme builds the page again. The new one puts the keyboard back on the theme that was picked.</summary>
    public bool FocusCurrent { get; set; }

    private void ShowThemes()
    {
        var current = Saved.Current.Id;
        ThemeCardGroup Group(string name, IReadOnlyList<Theme> themes) => new(name, themes.Select(t => new ThemeCard(t, t.Id == current)).ToList());
        var groups = BuiltInThemes.Groups.Select(g => Group(g.Name, g.Themes));
        Groups = (Saved.CustomThemes.Count > 0 ? groups.Prepend(Group("Yours", Saved.CustomThemes)) : groups).ToList();
        OnPropertyChanged(nameof(IsCustom));
        OnPropertyChanged(nameof(AddToolTip));
        NewThemeCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private async Task Pick(ThemeCard card)
    {
        if ((card.IsCurrent && !IsEditing) || !await UnsavedChanges.MayLeaveAsync(this))
            return;
        IsEditing = false;
        FocusCurrent = true;
        Apply(Saved with { ThemeId = card.Theme.Id });
    }

    [RelayCommand(CanExecute = nameof(CanAdd))]
    private void NewTheme()
    {
        static string NameFor(int number) => number == 1 ? "My theme" : $"My theme {number}";
        var number = 1;
        while (Saved.CustomThemes.Any(t => t.Name == NameFor(number)))
            number++;
        Open(Saved.Current with { Id = Guid.NewGuid().ToString("N"), Name = NameFor(number) });
    }

    [RelayCommand]
    private void EditTheme()
    {
        if (IsCustom)
            Open(Saved.Current);
    }

    private void Open(Theme theme)
    {
        _loading = true;
        _start = theme;
        Name = theme.Name;
        Corners = theme.Corners;
        foreach (var (part, hex) in Parts.Zip([theme.Background, theme.Primary, theme.Secondary, theme.Tertiary]))
            part.Hex = hex;
        _loading = false;
        IsEditing = true;
        OnPropertyChanged(nameof(IsExisting));
        ShowSample();
    }

    private Theme Edited => new(_start!.Id, Name.Trim(), Parts[0].Color.ToHex(), Parts[1].Color.ToHex(), Parts[2].Color.ToHex(), Parts[3].Color.ToHex(), Corners);

    partial void OnCornersChanged(ThemeCorners value) => ShowSample();
    partial void OnNameChanged(string value) => Problem = "";

    private void ShowSample()
    {
        if (_loading || _start is null)
            return;
        Problem = "";
        var theme = Edited;
        Sample = new ThemeLook(theme);
        var made = ThemePalette.Create(theme);
        var changed = Parts.Zip(["Background", "Accent", "Secondary", "Tertiary"])
            .Where(p => made[p.Second] != p.First.Color.ToHex())
            .Select(p => p.First.Label.ToLowerInvariant()).ToList();
        Note = changed.Count == 0 ? "" : $"Adjusted a little so everything stays readable: {string.Join(", ", changed)}.";
    }

    [RelayCommand]
    private Task SaveTheme() => SaveChangesAsync();

    [RelayCommand]
    private void CancelEditing() => IsEditing = false;

    [RelayCommand]
    private void DeleteTheme()
    {
        if (_start is not { } theme || !IsExisting
            || !Dialogs.Confirm($"Delete \"{theme.Name}\"?", "You can't get it back. ClipForge goes back to Dark Mode if this theme is in use.", "Delete theme", destructive: true))
            return;
        IsEditing = false;
        Apply(Saved with { CustomThemes = Saved.CustomThemes.Where(t => t.Id != theme.Id).ToList() });
    }

    private bool Apply(AppearanceSettings next)
    {
        try
        {
            _services.UpdateAppearance(next);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Dialogs.Tell("Couldn't save the theme", ex.Message);
            return false;
        }
    }

    // ---- IUnsavedChanges ---------------------------------------------------

    public bool HasUnsavedChanges => IsEditing && _start is { } start && (Edited != start || !IsExisting || Parts.Any(p => !p.IsValid));

    public string UnsavedText => $"Your theme \"{(string.IsNullOrWhiteSpace(Name) ? "My theme" : Name.Trim())}\" isn't saved yet.";

    public Task<bool> SaveChangesAsync() => Task.FromResult(SaveEdited());

    public void DiscardChanges() => IsEditing = false;

    private bool SaveEdited()
    {
        if (Parts.FirstOrDefault(p => !p.IsValid) is { } bad)
        {
            SelectedPart = bad;
            Problem = $"{bad.Label} needs a hex code like #FF7A33.";
            return false;
        }
        if (string.IsNullOrWhiteSpace(Name))
        {
            Problem = "Give the theme a name.";
            return false;
        }
        var theme = Edited;
        var themes = IsExisting ? Saved.CustomThemes.Select(t => t.Id == theme.Id ? theme : t) : Saved.CustomThemes.Append(theme);
        FocusCurrent = true;
        var wasEditing = IsEditing;
        IsEditing = false; // before the page is built again, so it opens without the editor
        if (Apply(Saved with { CustomThemes = themes.ToList(), ThemeId = theme.Id }))
            return true;
        IsEditing = wasEditing;
        return false;
    }
}
