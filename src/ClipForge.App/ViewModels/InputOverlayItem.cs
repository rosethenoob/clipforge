using System;
using System.Collections.Generic;
using System.Windows.Media.Imaging;
using ClipForge.App.Services;
using ClipForge.Core.Plugins;
using ClipForge.Core.Settings;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClipForge.App.ViewModels;

/// <summary>
/// One input overlay on the Preview page: its settings, and its box on the picture. Every change goes through
/// <see cref="Settings"/> and is reported with <see cref="Changed"/>, so dragging, sliders and buttons can't disagree.
/// </summary>
public sealed partial class InputOverlayItem : ObservableObject
{
    private const double DefaultAspect = 2.0;

    private double _pictureWidth;
    private double _pictureHeight;
    /// <summary>Where the size slider or keys started. Every size is worked out from here, so going back ends in the same place.</summary>
    private OverlayPlacement? _resizeStart;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private string _problem = "";
    [ObservableProperty] private BitmapSource? _picture;

    public InputOverlayItem(InputOverlaySettings settings, InputOverlayPreset? preset)
    {
        Settings = settings;
        Preset = preset;
        LoadPicture();
    }

    /// <summary>The overlay and what was changed, for the undo button. Repeats of the same change become one undo step.</summary>
    public event Action<InputOverlayItem, string>? Changed;

    public InputOverlaySettings Settings { get; private set; }
    /// <summary>Null when the preset's files are gone.</summary>
    public InputOverlayPreset? Preset { get; private set; }

    public string Name => Preset?.Name ?? "Missing preset";
    public IReadOnlyList<OverlayImage> Images => Preset?.Images ?? [];
    public bool HasSeveralImages => Images.Count > 1;
    public bool UsesGamepad => Preset?.Layout.UsesGamepad == true;
    public bool UsesMouseMovement => Preset?.Layout.UsesMouseMovement == true;
    public bool UsesKeyboard => Preset?.Layout.UsesKeyboard == true;

    public bool Enabled
    {
        get => Settings.Enabled;
        set => Update(Settings with { Enabled = value }, value ? "turning on" : "turning off");
    }

    public OverlayImage? Image
    {
        get => Preset?.ImageFor(Settings.Image);
        set
        {
            // A ComboBox clears its selection while its list is replaced.
            if (value is null || value.FileName == Settings.Image)
                return;
            Update(Settings with { Image = value.FileName }, "look");
            LoadPicture();
        }
    }

    public double SizePercent
    {
        get => Settings.Height * 100;
        set
        {
            if (Locked)
                return;
            var start = _resizeStart ?? Placement;
            Place(start.Resize(value / 100, Aspect, PictureAspect), "resizing");
            _resizeStart = start;
        }
    }

    public bool Locked
    {
        get => Settings.Locked;
        set => Update(Settings with { Locked = value }, value ? "locking" : "unlocking");
    }

    public bool CanMove => !Locked;
    public string PositionHint => Locked ? "This overlay is locked. Unlock it to move or resize it." : "Drag the overlay on the preview, or pick a spot:";
    public string LockGlyph => Locked ? "\uE72E" : "\uE785";
    public string LockToolTip => Locked ? "Unlock, so it can be moved again (Ctrl+L)" : "Lock it in place (Ctrl+L)";

    public double OpacityPercent
    {
        get => Settings.Opacity * 100;
        set => Update(Settings with { Opacity = value / 100 }, "opacity");
    }

    public InputOverlayShow Show
    {
        get => Settings.Show;
        set => Update(Settings with { Show = value }, "when it shows");
    }

    public string Controller
    {
        get => Settings.Controller;
        set
        {
            // Null comes from the ComboBox while its list is replaced. "Any controller" is "".
            if (value is not null)
                Update(Settings with { Controller = value }, "controller");
        }
    }

    public ControllerInputMode ControllerMode
    {
        get => Settings.ControllerMode;
        set
        {
            // Each mode has its own names for the same controller, so a chosen one wouldn't be found anymore.
            if (value != Settings.ControllerMode)
                Update(Settings with { ControllerMode = value, Controller = "" }, "input mode");
        }
    }

    /// <summary>Makes the controller list select the saved choice again after it was replaced.</summary>
    public void ReselectController() => OnPropertyChanged(nameof(Controller));

    public int MouseSensitivity
    {
        get => Settings.MouseSensitivity;
        set => Update(Settings with { MouseSensitivity = value }, "mouse sensitivity");
    }

    public bool ShowsBox => Enabled && _pictureHeight > 0;
    public bool ShowsStandIn => ShowsBox && !IsLive;

    // The box in pixels of the picture on screen.
    public double BoxWidth => Placement.WidthFor(Aspect, PictureAspect) * _pictureWidth;
    public double BoxHeight => Settings.Height * _pictureHeight;
    public double BoxLeft => Settings.CenterX * _pictureWidth - BoxWidth / 2;
    public double BoxTop => Settings.CenterY * _pictureHeight - BoxHeight / 2;
    /// <summary>Smaller boxes lie on top, so a large overlay can't cover the one inside it.</summary>
    public int BoxOrder => -(int)(BoxWidth * BoxHeight);

    public bool Contains(double x, double y) =>
        ShowsBox && x >= BoxLeft && y >= BoxTop && x <= BoxLeft + BoxWidth && y <= BoxTop + BoxHeight;

    private OverlayPlacement Placement => new(Settings.CenterX, Settings.CenterY, Settings.Height);
    private double Aspect => Preset is { } preset ? (double)preset.Layout.Width / preset.Layout.Height : DefaultAspect;
    private double PictureAspect => _pictureHeight > 0 ? _pictureWidth / _pictureHeight : 16.0 / 9;

    public void SetPictureSize(double width, double height)
    {
        (_pictureWidth, _pictureHeight) = (width, height);
        NotifyBox();
    }

    public void ChangePreset(InputOverlayPreset preset)
    {
        Preset = preset;
        Update(Settings with { Preset = preset.Id, Image = "" }, "preset");
        Place(Placement, "preset"); // a wider preset may stick out at the same height
        LoadPicture();
        OnPropertyChanged(string.Empty);
    }

    /// <summary>Moves by a distance in pixels of the picture on screen.</summary>
    public void MoveBy(double dx, double dy) => MoveFrom(Settings, dx, dy);

    /// <summary>
    /// Moves to a distance in pixels from where it was in <paramref name="start"/>. A drag passes the same start each
    /// time, so the overlay meets the pointer again after it was held back at the picture's edge.
    /// </summary>
    public void MoveFrom(InputOverlaySettings start, double dx, double dy)
    {
        if (!Locked && _pictureWidth > 0 && _pictureHeight > 0)
            Place(Placement with { CenterX = start.CenterX + dx / _pictureWidth, CenterY = start.CenterY + dy / _pictureHeight }, "moving");
    }

    /// <summary>Resizes by dragging a corner (column and row are -1 or 1) by a distance in pixels. The opposite corner stays.</summary>
    public void DragCorner(int column, int row, double dx, double dy)
    {
        if (!Locked && _pictureWidth > 0 && _pictureHeight > 0)
            Place(Placement.DragCorner(column, row, dx / _pictureWidth, dy / _pictureHeight, Aspect, PictureAspect), "resizing");
    }

    public void SnapTo(int column, int row)
    {
        if (!Locked)
            Place(Placement.SnapTo(column, row, Aspect, PictureAspect), "position");
    }

    private void Place(OverlayPlacement placement, string change)
    {
        _resizeStart = null;
        var inside = placement.KeepInside(Aspect, PictureAspect);
        Update(Settings with { CenterX = inside.CenterX, CenterY = inside.CenterY, Height = inside.Height }, change);
    }

    /// <summary>Takes over settings from undo or redo, without reporting them as a new change.</summary>
    public void Restore(InputOverlaySettings settings, InputOverlayPreset? preset)
    {
        Settings = settings;
        Preset = preset;
        _resizeStart = null;
        LoadPicture();
        OnPropertyChanged(string.Empty);
    }

    private void Update(InputOverlaySettings next, string change)
    {
        if (next == Settings)
            return;
        Settings = next;
        OnPropertyChanged(nameof(Locked));
        OnPropertyChanged(nameof(CanMove));
        OnPropertyChanged(nameof(PositionHint));
        OnPropertyChanged(nameof(LockGlyph));
        OnPropertyChanged(nameof(LockToolTip));
        OnPropertyChanged(nameof(Enabled));
        OnPropertyChanged(nameof(Image));
        OnPropertyChanged(nameof(SizePercent));
        OnPropertyChanged(nameof(OpacityPercent));
        OnPropertyChanged(nameof(Show));
        OnPropertyChanged(nameof(Controller));
        OnPropertyChanged(nameof(ControllerMode));
        OnPropertyChanged(nameof(MouseSensitivity));
        NotifyBox();
        Changed?.Invoke(this, change);
    }

    partial void OnIsLiveChanged(bool value) => OnPropertyChanged(nameof(ShowsStandIn));

    private void NotifyBox()
    {
        OnPropertyChanged(nameof(BoxWidth));
        OnPropertyChanged(nameof(BoxHeight));
        OnPropertyChanged(nameof(BoxLeft));
        OnPropertyChanged(nameof(BoxTop));
        OnPropertyChanged(nameof(BoxOrder));
        OnPropertyChanged(nameof(ShowsBox));
        OnPropertyChanged(nameof(ShowsStandIn));
    }

    private void LoadPicture()
    {
        Picture = Preset is { } preset ? OverlayPictures.Get(preset, preset.ImageFor(Settings.Image)) : null;
        Problem = Preset is null
            ? "This preset's files are gone. Pick another preset or remove the overlay."
            : Picture is null ? "This preset's image couldn't be opened." : "";
    }
}
