using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClipForge.Core.Editing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>A named look for the color chips.</summary>
public sealed record ColorPresetChoice(string Name, ColorAdjust Look);

/// <summary>An animation for the in/out pickers, with its plain-language name.</summary>
public sealed record AnimationChoice(ItemAnimation Value, string Label)
{
    public static IReadOnlyList<AnimationChoice> All { get; } =
    [
        new(ItemAnimation.None, "None"),
        new(ItemAnimation.Fade, "Fade"),
        new(ItemAnimation.SlideLeft, "Slide left"),
        new(ItemAnimation.SlideRight, "Slide right"),
        new(ItemAnimation.SlideUp, "Slide up"),
        new(ItemAnimation.SlideDown, "Slide down"),
    ];

    public static AnimationChoice For(ItemAnimation value) => All.FirstOrDefault(c => c.Value == value) ?? All[0];
}

/// <summary>
/// Editor stage 3: clip color, overlay opacity and animation, text items and
/// timed captions (with SRT import/export).
/// </summary>
/// <remarks>
/// Same rules as the other inspector panels: every field writes through a
/// pure <see cref="TimelineEdits"/> call with a merge key per field and item,
/// so a slider drag or a typing burst is one undo step, and
/// <c>_syncingInspector</c> stops the sync from writing back.
/// </remarks>
public sealed partial class EditorViewModel
{
    public IReadOnlyList<ColorPresetChoice> ColorPresetChoices { get; } = ColorPresets.All.Select(p => new ColorPresetChoice(p.Name, p.Look)).ToList();
    public static IReadOnlyList<AnimationChoice> AnimationChoices => AnimationChoice.All;
    public static IReadOnlyList<string> TextFonts { get; } = ["Segoe UI", "Arial", "Impact", "Georgia", "Consolas", "Comic Sans MS", "Trebuchet MS", "Verdana"];

    // ---- Color (Clip tab) -------------------------------------------------------

    // UI scale: brightness/temperature -100..100, contrast/saturation in % (100 = unchanged).
    [ObservableProperty] private double _colorBrightness;
    [ObservableProperty] private double _colorContrast = 100;
    [ObservableProperty] private double _colorSaturation = 100;
    [ObservableProperty] private double _colorTemperature;

    /// <summary>The look the color sliders describe right now.</summary>
    public ColorAdjust CurrentLook => new()
    {
        Brightness = ColorBrightness / 200,
        Contrast = ColorContrast / 100,
        Saturation = ColorSaturation / 100,
        Temperature = ColorTemperature / 100,
    };

    /// <summary>Raised when the look under the playhead may have changed, so the view can update its shader.</summary>
    public event Action? LookChanged;

    partial void OnColorBrightnessChanged(double value) => SetLook("brightness");
    partial void OnColorContrastChanged(double value) => SetLook("contrast");
    partial void OnColorSaturationChanged(double value) => SetLook("saturation");
    partial void OnColorTemperatureChanged(double value) => SetLook("warmth");

    private void SetLook(string what)
    {
        if (_syncingInspector || SelectedClip is not { } clip || Locked())
            return;
        ApplyTimeline($"change {what}", TimelineEdits.SetColor(Timeline, clip.Id, CurrentLook), $"color-{what}-{clip.Id}");
        LookChanged?.Invoke();
    }

    [RelayCommand]
    private void ApplyColorPreset(ColorPresetChoice? choice)
    {
        if (choice is null || SelectedClip is not { } clip || Locked())
            return;
        ApplyTimeline($"use the {choice.Name.ToLowerInvariant()} look", TimelineEdits.SetColor(Timeline, clip.Id, choice.Look));
        SyncColorPanel();
        LookChanged?.Invoke();
    }

    [RelayCommand]
    private void ColorToAllClips()
    {
        if (SelectedClip is not { } clip || Locked())
            return;
        var look = clip.Color;
        var timeline = Timeline;
        foreach (var other in timeline.Clips)
            timeline = TimelineEdits.SetColor(timeline, other.Id, look).Timeline;
        ApplyTimeline("use this look on every clip", new EditResult(timeline));
        Message = look is null ? "Every clip is back to its original colors." : "Every clip now uses this look.";
        LookChanged?.Invoke();
    }

    private void SyncColorPanel()
    {
        var look = SelectedClip?.Color ?? ColorAdjust.Neutral;
        var wasSyncing = _syncingInspector;
        _syncingInspector = true;
        try
        {
            ColorBrightness = Math.Round(look.Brightness * 200);
            ColorContrast = Math.Round(look.Contrast * 100);
            ColorSaturation = Math.Round(look.Saturation * 100);
            ColorTemperature = Math.Round(look.Temperature * 100);
        }
        finally
        {
            _syncingInspector = wasSyncing;
        }
    }

    // ---- Overlay opacity and animation --------------------------------------------

    [ObservableProperty] private double _overlayOpacity = 100;
    [ObservableProperty] private AnimationChoice _overlayAnimateIn = AnimationChoice.All[0];
    [ObservableProperty] private AnimationChoice _overlayAnimateOut = AnimationChoice.All[0];

    [ObservableProperty] private double _overlayRotation;

    partial void OnOverlayOpacityChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Opacity, value / 100, "opacity"))
            UpdateOverlay("opacity", o => o with { Opacity = Math.Clamp(value / 100, 0, 1) });
    }

    partial void OnOverlayRotationChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Rotation, value, "rotation"))
            UpdateOverlay("rotation", o => o with { Rotation = value });
    }
    partial void OnOverlayAnimateInChanged(AnimationChoice value) => UpdateOverlay("animation", o => o with { AnimateIn = value?.Value ?? ItemAnimation.None });
    partial void OnOverlayAnimateOutChanged(AnimationChoice value) => UpdateOverlay("animation", o => o with { AnimateOut = value?.Value ?? ItemAnimation.None });

    // ---- Text items --------------------------------------------------------------

    public TextClip? SelectedText => Timeline.Texts.FirstOrDefault(t => SelectedIds.Contains(t.Id));
    public bool HasSelectedText => SelectedText is not null;

    [ObservableProperty] private string _textContent = "";
    [ObservableProperty] private string _textFont = "Segoe UI";
    [ObservableProperty] private double _textSize = 7;
    [ObservableProperty] private bool _textBold = true;
    [ObservableProperty] private bool _textItalic;
    [ObservableProperty] private string _textColor = "FFFFFF";
    [ObservableProperty] private double _textOutline = 8;
    [ObservableProperty] private bool _textBox;
    [ObservableProperty] private double _textOpacity = 100;
    [ObservableProperty] private double _textX = 50;
    [ObservableProperty] private double _textY = 20;
    [ObservableProperty] private double _textRotation;
    [ObservableProperty] private AnimationChoice _textAnimateIn = AnimationChoice.For(ItemAnimation.Fade);
    [ObservableProperty] private AnimationChoice _textAnimateOut = AnimationChoice.For(ItemAnimation.Fade);

    /// <summary>Text colours offered as swatches (RRGGBB).</summary>
    public static IReadOnlyList<string> TextColors { get; } = ["FFFFFF", "000000", "FFD23F", "FF4D6D", "4DD0E1", "7CFC8A", "B388FF", "FF9F43"];

    partial void OnTextContentChanged(string value) => UpdateText("text", t => t with { Text = value ?? "" });
    partial void OnTextFontChanged(string value) => UpdateText("font", t => t with { Style = t.Style with { Font = string.IsNullOrWhiteSpace(value) ? "Segoe UI" : value } });
    // Animated, size is a keyframe of the multiplier on the style's size.
    partial void OnTextSizeChanged(double value)
    {
        if (SelectedText is { } text && TryKey(AnimatedProperty.Scale, value / 100 / Math.Max(0.001, text.Style.Size), "size"))
            return;
        UpdateText("size", t => t with { Style = t.Style with { Size = value / 100 } });
    }

    partial void OnTextBoldChanged(bool value) => UpdateText("bold", t => t with { Style = t.Style with { Bold = value } });
    partial void OnTextItalicChanged(bool value) => UpdateText("italic", t => t with { Style = t.Style with { Italic = value } });
    partial void OnTextColorChanged(string value) => UpdateText("color", t => t with { Style = t.Style with { Color = value } });
    partial void OnTextOutlineChanged(double value) => UpdateText("outline", t => t with { Style = t.Style with { Outline = value / 100 } });
    partial void OnTextBoxChanged(bool value) => UpdateText("background", t => t with { Style = t.Style with { Box = value } });
    partial void OnTextOpacityChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Opacity, value / 100, "opacity"))
            UpdateText("opacity", t => t with { Opacity = value / 100 });
    }

    partial void OnTextXChanged(double value)
    {
        if (!TryKey(AnimatedProperty.X, value / 100, "position"))
            UpdateText("position", t => t with { X = value / 100 });
    }

    partial void OnTextYChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Y, value / 100, "position"))
            UpdateText("position", t => t with { Y = value / 100 });
    }

    partial void OnTextRotationChanged(double value)
    {
        if (!TryKey(AnimatedProperty.Rotation, value, "rotation"))
            UpdateText("rotation", t => t with { Rotation = value });
    }
    partial void OnTextAnimateInChanged(AnimationChoice value) => UpdateText("animation", t => t with { AnimateIn = value?.Value ?? ItemAnimation.None });
    partial void OnTextAnimateOutChanged(AnimationChoice value) => UpdateText("animation", t => t with { AnimateOut = value?.Value ?? ItemAnimation.None });

    [RelayCommand]
    private void SetTextColor(string? hex)
    {
        if (hex is { Length: 6 })
            TextColor = hex;
    }

    /// <summary>Adds a text item at the playhead, selects it and opens the Text tab (T for text is taken by transitions; this is Ctrl+T).</summary>
    [RelayCommand]
    private void AddText()
    {
        if (Project is null)
            return;
        if (Timeline.TextsLocked)
        {
            LockedLane();
            return;
        }
        var result = TimelineEdits.AddText(Timeline, Playhead);
        ApplyTimeline("add text", result);
        if (result.ClipId is { } id)
        {
            SelectedIds = [id];
            InspectorTab = InspectorTab.Text;
            FocusTextRequested?.Invoke();
        }
    }

    /// <summary>Asks the view to put the cursor in the text box (after adding a text item).</summary>
    public event Action? FocusTextRequested;

    /// <summary>Viewer drag of the selected text: sets its centre directly, one undo step per drag.</summary>
    public void SetTextPosition(double x, double y, string mergeKey)
    {
        if (SelectedText is not { } text || Timeline.TextsLocked)
            return;
        var result = text.IsAnimated(AnimatedProperty.X) || text.IsAnimated(AnimatedProperty.Y)
            ? KeyBoth(text, x, y)
            : TimelineEdits.UpdateText(Timeline, text.Id, t => t with { X = x, Y = y });
        ApplyTimeline("move text", result, mergeKey);
        SyncTextPanels();
        SyncKeyframes();
    }

    private void UpdateText(string what, Func<TextClip, TextClip> change)
    {
        if (_syncingInspector || SelectedText is not { } text)
            return;
        if (Timeline.TextsLocked)
        {
            LockedLane();
            return;
        }
        ApplyTimeline($"change {what}", TimelineEdits.UpdateText(Timeline, text.Id, change), $"text-{what}-{text.Id}");
    }

    // ---- Captions ----------------------------------------------------------------

    public CaptionCue? SelectedCaption => Timeline.Captions.FirstOrDefault(c => SelectedIds.Contains(c.Id));
    public bool HasSelectedCaption => SelectedCaption is not null;
    public IReadOnlyList<CaptionCue> CaptionCues => Timeline.Captions;
    public bool HasCaptions => Timeline.Captions.Count > 0;

    [ObservableProperty] private string _captionText = "";
    [ObservableProperty] private double _captionSize = 5.5;
    [ObservableProperty] private double _captionPosition = 86;
    [ObservableProperty] private bool _captionBox = true;

    partial void OnCaptionTextChanged(string value)
    {
        if (_syncingInspector || SelectedCaption is not { } cue || CaptionsLocked())
            return;
        ApplyTimeline("edit caption", TimelineEdits.UpdateCaption(Timeline, cue.Id, value ?? ""), $"caption-text-{cue.Id}");
    }

    partial void OnCaptionSizeChanged(double value) => UpdateCaptionLook("caption size", t => t with { CaptionStyle = t.CaptionStyle with { Size = Math.Clamp(value / 100, 0.02, 0.2) } });
    partial void OnCaptionPositionChanged(double value) => UpdateCaptionLook("caption position", t => t with { CaptionY = Math.Clamp(value / 100, 0.05, 0.95) });
    partial void OnCaptionBoxChanged(bool value) => UpdateCaptionLook("caption background", t => t with { CaptionStyle = t.CaptionStyle with { Box = value, Outline = value ? 0 : 0.08 } });

    private void UpdateCaptionLook(string what, Func<Timeline, Timeline> change)
    {
        if (_syncingInspector || Project is not { } project || CaptionsLocked())
            return;
        Apply($"change {what}", project with { Timeline = change(project.Timeline) }, $"captions-{what}");
    }

    /// <summary>Adds an empty caption at the playhead (or right after the caption under it) and selects it for typing.</summary>
    [RelayCommand]
    private void AddCaption()
    {
        if (Project is null || CaptionsLocked())
            return;
        var result = TimelineEdits.AddCaption(Timeline, Playhead);
        ApplyTimeline("add caption", result);
        if (result.ClipId is { } id)
        {
            SelectedIds = [id];
            InspectorTab = InspectorTab.Text;
            FocusCaptionRequested?.Invoke();
        }
    }

    /// <summary>Asks the view to put the cursor in the caption box.</summary>
    public event Action? FocusCaptionRequested;

    /// <summary>Selecting a cue in the list jumps the playhead to it.</summary>
    [RelayCommand]
    private void GoToCaption(CaptionCue? cue)
    {
        if (cue is null)
            return;
        SelectedIds = [cue.Id];
        Seek(cue.Start);
    }

    [RelayCommand]
    private void ImportCaptions()
    {
        if (Project is null || CaptionsLocked())
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import captions",
            Filter = "Subtitles (*.srt)|*.srt|All files|*.*",
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            var info = new FileInfo(dialog.FileName);
            // A subtitle file is small; anything huge is the wrong file.
            if (info.Length > 5 * 1024 * 1024)
            {
                Message = "That file is too big to be a subtitle file.";
                return;
            }
            var cues = Srt.Parse(File.ReadAllText(dialog.FileName));
            if (cues.Count == 0)
            {
                Message = "No captions found in that file. Check that it's an .srt subtitle file.";
                return;
            }
            var replace = Timeline.Captions.Count == 0 || Confirm(
                $"You have {Timeline.Captions.Count} captions. This file has {cues.Count}. You can undo this.", "Replace your captions?");
            if (!replace)
                return;
            var result = TimelineEdits.ReplaceCaptions(Timeline, cues);
            ApplyTimeline("import captions", result);
            var outside = cues.Count(c => c.Start >= Timeline.Duration);
            Message = outside > 0
                ? $"Imported {Timeline.Captions.Count} captions. {outside} start after the video ends, so they won't show in the export."
                : $"Imported {Timeline.Captions.Count} captions.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't read that file: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ExportCaptions()
    {
        if (Project is not { } project || Timeline.Captions.Count == 0)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save captions",
            Filter = "Subtitles (*.srt)|*.srt",
            FileName = ClipForge.Core.Library.ClipPathBuilder.SanitizeSegment(project.Name) + ".srt",
        };
        if (dialog.ShowDialog() != true)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, Srt.Write(Timeline.Captions));
            Message = $"Saved {Timeline.Captions.Count} captions to {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = $"Couldn't save the captions: {ex.Message}";
        }
    }

    private bool CaptionsLocked()
    {
        if (!Timeline.CaptionsLocked)
            return false;
        LockedLane();
        return true;
    }

    /// <summary>Asks before replacing captions (text, title); a hook so tests and snapshots don't open a dialog.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (text, title) =>
        Services.Dialogs.Confirm(title, text, "Replace captions");

    // ---- Sync ----------------------------------------------------------------------

    /// <summary>Copies the selected text/caption and the clip's look into the fields. Called from <see cref="SyncItemPanels"/>.</summary>
    private void SyncTextPanels()
    {
        var wasSyncing = _syncingInspector;
        _syncingInspector = true;
        try
        {
            if (SelectedText is { } t)
            {
                TextContent = t.Text;
                TextFont = t.Style.Font;
                TextSize = Math.Round(t.Style.Size * 100, 1);
                TextBold = t.Style.Bold;
                TextItalic = t.Style.Italic;
                TextColor = t.Style.Color;
                TextOutline = Math.Round(t.Style.Outline * 100);
                TextBox = t.Style.Box;
                TextOpacity = Math.Round(t.Opacity * 100);
                TextX = Math.Round(t.X * 100, 1);
                TextY = Math.Round(t.Y * 100, 1);
                TextRotation = Math.Round(t.Rotation);
                TextAnimateIn = AnimationChoice.For(t.AnimateIn);
                TextAnimateOut = AnimationChoice.For(t.AnimateOut);
            }
            if (SelectedCaption is { } c)
                CaptionText = c.Text;
            CaptionSize = Math.Round(Timeline.CaptionStyle.Size * 100, 1);
            CaptionPosition = Math.Round(Timeline.CaptionY * 100);
            CaptionBox = Timeline.CaptionStyle.Box;
            if (SelectedOverlay is { } o)
            {
                OverlayOpacity = Math.Round(o.Opacity * 100);
                OverlayRotation = Math.Round(o.Rotation);
                OverlayAnimateIn = AnimationChoice.For(o.AnimateIn);
                OverlayAnimateOut = AnimationChoice.For(o.AnimateOut);
            }
        }
        finally
        {
            _syncingInspector = wasSyncing;
        }
        SyncColorPanel();
        foreach (var name in TextPanelProperties)
            OnPropertyChanged(name);
        LookChanged?.Invoke();
    }

    private static readonly string[] TextPanelProperties =
    [
        nameof(SelectedText), nameof(HasSelectedText), nameof(SelectedCaption), nameof(HasSelectedCaption),
        nameof(CaptionCues), nameof(HasCaptions),
    ];

    /// <summary>Formats a cue's start for the caption list (m:ss.f).</summary>
    public static string CueTime(long ticks) =>
        TimeSpan.FromTicks(ticks * (TimeSpan.TicksPerSecond / Ticks.PerSecond)).ToString(@"m\:ss\.f", CultureInfo.InvariantCulture);
}
