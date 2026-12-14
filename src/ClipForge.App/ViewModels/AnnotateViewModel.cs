using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ClipForge.App.Editor;
using ClipForge.App.Services;
using ClipForge.Core.Editing;
using ClipForge.Core.Library;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace ClipForge.App.ViewModels;

/// <summary>The markup tools: the mark kinds plus Select and Crop, which make no marks.</summary>
public enum MarkupTool { Select, Arrow, Line, Box, Ellipse, Pen, Highlighter, Text, Blur, Crop }

/// <summary>One colour swatch in the options bar.</summary>
public sealed record AnnotationColor(string Name, string Hex)
{
    public Brush Brush { get; } = MakeBrush(Hex);

    private static SolidColorBrush MakeBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#" + hex));
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Marking up one screenshot: the document and its undo history, the current
/// tool and style, the pointer state while dragging, and saving the result as
/// a COPY. The original file is only ever read.
/// </summary>
/// <remarks>
/// The view passes pointer positions as 0..1 of the image (see
/// <see cref="PointerDown"/>), so nothing here depends on zoom except hit
/// tolerance and outline thickness. Every finished edit goes through
/// <see cref="EditHistory{T}"/> with a label ("Undo arrow"); a drag (moving a
/// mark, dragging the size slider) is merged into one step.
/// </remarks>
public sealed partial class AnnotateViewModel : ObservableObject
{
    /// <summary>Slider step → line width as a fraction of the image height (step 3 ≈ 5 px on 1080p).</summary>
    private const double SizePerStep = 0.0015;
    private const double ClickSlopScreenPixels = 6;

    private readonly AppServices _services;
    private readonly ClipRecord _original;
    private readonly AnnotationRenderer? _renderer;
    private readonly EditHistory<ScreenshotDocument> _history;
    private ScreenshotDocument _saved;

    // Pointer state, alive between PointerDown and PointerUp.
    private Annotation? _drawing;
    private NormalizedPoint _dragStart;
    private ScreenshotDocument? _dragStartDocument;
    private int _dragSerial;
    private bool _cropping;

    // In-place text editing.
    private string? _editingId;
    private NormalizedPoint _editorPoint;

    // Set while copying a selected mark's style into the options, so that doesn't edit the mark back.
    private bool _syncingOptions;

    [ObservableProperty] private MarkupTool _tool = MarkupTool.Arrow;
    [ObservableProperty] private AnnotationColor _color;
    [ObservableProperty] private double _sizeStep = 3;
    [ObservableProperty] private bool _bold = true;
    [ObservableProperty] private int _blurStrength = 2;
    [ObservableProperty] private string _customColor = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private DrawingImage? _picture;
    [ObservableProperty] private double _zoom = 1;
    [ObservableProperty] private string? _selectedId;
    [ObservableProperty] private CropRect? _pendingCrop;
    [ObservableProperty] private bool _isEditingText;
    [ObservableProperty] private string _editorText = "";

    public static IReadOnlyList<AnnotationColor> Colors { get; } =
    [
        new("Red", "FF3B30"), new("Yellow", "FFD60A"), new("Green", "30D158"), new("Blue", "0A84FF"), new("White", "FFFFFF"), new("Black", "000000"),
    ];

    public AnnotateViewModel(AppServices services, ClipRecord original)
    {
        _services = services;
        _original = original;
        _color = Colors[0];
        Source = Load(original.FilePath);
        Title = Path.GetFileName(original.FilePath);
        var document = ScreenshotDocument.Create(Source?.PixelWidth ?? 1, Source?.PixelHeight ?? 1);
        _history = new EditHistory<ScreenshotDocument>(document, limit: 100);
        _history.Changed += OnHistoryChanged;
        _saved = document;
        if (Source is not null)
            _renderer = new AnnotationRenderer(Source);
        Redraw();
    }

    /// <summary>Asks the view to fit the picture in view (after load, rotate or crop).</summary>
    public event Action? FitRequested;

    /// <summary>The screenshot as loaded, or null if it couldn't be read.</summary>
    public BitmapSource? Source { get; }
    public string Title { get; }
    public ClipRecord Original => _original;
    public ScreenshotDocument Document => _history.Current;
    public bool HasChanges => !ReferenceEquals(Document, _saved);

    public int ImageWidth => Document.Width;
    public int ImageHeight => Document.Height;
    public string SizeText => $"{Document.Width} × {Document.Height}";
    public string ZoomText => $"{Math.Round(Zoom * 100)} %";

    public bool CanUndo => _history.CanUndo;
    public bool CanRedo => _history.CanRedo;
    public string UndoTip => _history.UndoLabel is { } label ? $"Undo {label} (Ctrl+Z)" : "Nothing to undo";
    public string RedoTip => _history.RedoLabel is { } label ? $"Redo {label} (Ctrl+Y)" : "Nothing to redo";

    private Annotation? Selected => Document.Find(SelectedId);
    private double Size => Math.Clamp(SizePerStep * SizeStep, Annotation.MinSize, Annotation.MaxSize);

    // ---- Options bar visibility --------------------------------------------

    public bool ShowsStyle => Tool is not (MarkupTool.Blur or MarkupTool.Crop) && Selected?.Tool != AnnotationTool.Blur;
    public bool ShowsBold => Tool == MarkupTool.Text || Selected?.Tool == AnnotationTool.Text;
    public bool ShowsBlur => Tool == MarkupTool.Blur || Selected?.Tool == AnnotationTool.Blur;
    public bool ShowsCrop => Tool == MarkupTool.Crop;
    public bool HasSelection => Selected is not null;

    public string ToolHint => Tool switch
    {
        MarkupTool.Select => "Click a mark to select it, then drag to move it. Double-click text to change it. Delete removes it.",
        MarkupTool.Arrow => "Drag from where the arrow starts to what it points at. Hold Shift for straight angles.",
        MarkupTool.Line => "Drag to draw a line. Hold Shift for straight angles.",
        MarkupTool.Box => "Drag to draw a box. Hold Shift for a square.",
        MarkupTool.Ellipse => "Drag to draw a circle or oval. Hold Shift for a perfect circle.",
        MarkupTool.Pen => "Drag to draw freehand.",
        MarkupTool.Highlighter => "Drag over something to highlight it.",
        MarkupTool.Text => "Click where the text goes and type. Press Enter when you're done.",
        MarkupTool.Blur => "Drag over names, chat or anything else you want to hide.",
        MarkupTool.Crop => "Drag the area to keep, then press Enter or click Crop.",
        _ => "",
    };

    partial void OnToolChanged(MarkupTool value)
    {
        CommitText();
        if (value != MarkupTool.Crop)
            PendingCrop = null;
        if (value != MarkupTool.Select)
            SelectedId = null;
        OnPropertyChanged(nameof(ToolHint));
        NotifyOptions();
    }

    partial void OnSelectedIdChanged(string? value)
    {
        if (Selected is { } mark)
            CopyStyleFrom(mark);
        NotifyOptions();
        Redraw();
    }

    partial void OnZoomChanged(double value)
    {
        OnPropertyChanged(nameof(ZoomText));
        Redraw(); // selection outlines are drawn at a constant on-screen thickness
    }

    partial void OnPendingCropChanged(CropRect? value) => Redraw();

    private void NotifyOptions()
    {
        OnPropertyChanged(nameof(ShowsStyle));
        OnPropertyChanged(nameof(ShowsBold));
        OnPropertyChanged(nameof(ShowsBlur));
        OnPropertyChanged(nameof(ShowsCrop));
        OnPropertyChanged(nameof(HasSelection));
    }

    // ---- Style changes edit the selected mark too --------------------------

    partial void OnColorChanged(AnnotationColor value)
    {
        OnPropertyChanged(nameof(EditorBrush));
        if (!_syncingOptions && Selected is { } mark && mark.Tool != AnnotationTool.Blur)
            Apply("color change", mark with { Color = value.Hex }, $"colour:{mark.Id}");
    }

    partial void OnSizeStepChanged(double value)
    {
        OnPropertyChanged(nameof(EditorFontSize));
        // One merge key per mark: dragging the slider is a single undo step.
        if (!_syncingOptions && Selected is { } mark && mark.Tool != AnnotationTool.Blur)
            Apply("size change", mark with { Size = Size }, $"size:{mark.Id}");
    }

    partial void OnBoldChanged(bool value)
    {
        OnPropertyChanged(nameof(EditorWeight));
        if (!_syncingOptions && Selected is { Tool: AnnotationTool.Text } mark)
            Apply("bold change", mark with { Bold = value });
    }

    partial void OnBlurStrengthChanged(int value)
    {
        if (!_syncingOptions && Selected is { Tool: AnnotationTool.Blur } mark)
            Apply("blur change", mark with { BlockSize = Pixelate.BlockFor(Document.Height, value) });
    }

    private void Apply(string label, Annotation changed, string? mergeKey = null) =>
        _history.Do(label, Document.Replace(changed), mergeKey);

    private void CopyStyleFrom(Annotation mark)
    {
        _syncingOptions = true;
        try
        {
            Color = Colors.FirstOrDefault(c => c.Hex.Equals(mark.Color, StringComparison.OrdinalIgnoreCase)) ?? new AnnotationColor("Custom", mark.Color);
            SizeStep = Math.Clamp(Math.Round(mark.Size / SizePerStep), 1, 10);
            Bold = mark.Bold;
        }
        finally
        {
            _syncingOptions = false;
        }
    }

    // ---- Pointer (0..1 image coordinates from the view) ------------------

    public void PointerDown(NormalizedPoint point, bool shift, int clickCount = 1)
    {
        if (_renderer is null)
            return;
        CommitText();
        var tolerance = ClickSlopScreenPixels / Zoom;
        switch (Tool)
        {
            case MarkupTool.Select:
            {
                var hit = Document.HitTest(point, tolerance);
                SelectedId = hit;
                if (clickCount >= 2 && Document.Find(hit) is { Tool: AnnotationTool.Text } text)
                {
                    StartTextEdit(text, text.Points[0]);
                    return;
                }
                if (hit is not null)
                {
                    _dragStart = point;
                    _dragStartDocument = Document;
                    _dragSerial++;
                }
                return;
            }
            case MarkupTool.Text:
            {
                // Clicking existing text edits it rather than stacking new text on top.
                var hit = Document.Find(Document.HitTest(point, tolerance));
                if (hit is { Tool: AnnotationTool.Text })
                    StartTextEdit(hit, hit.Points[0]);
                else
                    StartTextEdit(null, point.Clamped());
                return;
            }
            case MarkupTool.Crop:
                _cropping = true;
                _dragStart = point.Clamped();
                PendingCrop = null;
                return;
            default:
            {
                var tool = ToMarkTool(Tool);
                var start = point.Clamped();
                _drawing = new Annotation(tool, [start, start], Color.Hex, Size)
                {
                    Bold = Bold,
                    BlockSize = Pixelate.BlockFor(Document.Height, BlurStrength),
                };
                SelectedId = null;
                Redraw();
                return;
            }
        }
    }

    public void PointerMove(NormalizedPoint point, bool shift)
    {
        if (_dragStartDocument is { } before && SelectedId is { } id)
        {
            _history.Do("move", before.Move(id, point.X - _dragStart.X, point.Y - _dragStart.Y), $"move:{_dragSerial}");
            return;
        }
        if (_cropping)
        {
            var end = point.Clamped();
            PendingCrop = new CropRect(Math.Min(_dragStart.X, end.X), Math.Min(_dragStart.Y, end.Y), Math.Abs(end.X - _dragStart.X), Math.Abs(end.Y - _dragStart.Y));
            return;
        }
        if (_drawing is not { } drawing)
            return;
        point = point.Clamped();
        _drawing = drawing.Tool is AnnotationTool.Pen or AnnotationTool.Highlighter
            ? drawing with { Points = [.. drawing.Points, point] }
            : drawing with { Points = [drawing.Points[0], shift ? Constrain(drawing.Tool, drawing.Points[0], point) : point] };
        Redraw();
    }

    public void PointerUp()
    {
        if (_dragStartDocument is not null)
        {
            _dragStartDocument = null;
            _history.EndMerge();
            return;
        }
        if (_cropping)
        {
            _cropping = false;
            if (PendingCrop is { Width: > 0.005, Height: > 0.005 })
                Message = "Press Enter or click Crop to keep this area. Esc cancels.";
            else
                PendingCrop = null;
            return;
        }
        if (_drawing is not { } finished)
            return;
        _drawing = null;
        if (finished.IsEmpty)
        {
            Redraw();
            return;
        }
        // Not selected afterwards: picking a colour for the NEXT mark mustn't recolour this one.
        _history.Do(Label(finished.Tool), Document.Add(finished));
    }

    /// <summary>
    /// Shift: lines and arrows snap to 45° steps, boxes and ellipses become
    /// square. Done in pixels; in 0..1 space a "square" on a wide image isn't.
    /// </summary>
    private NormalizedPoint Constrain(AnnotationTool tool, NormalizedPoint from, NormalizedPoint to)
    {
        double w = Document.Width, h = Document.Height;
        (double X, double Y) a = (from.X * w, from.Y * h), b = (to.X * w, to.Y * h);
        if (tool is AnnotationTool.Arrow or AnnotationTool.Line)
            b = Annotation.SnapAngle(a, b);
        else if (tool is AnnotationTool.Box or AnnotationTool.Ellipse or AnnotationTool.Blur)
        {
            var side = Math.Max(Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y));
            b = (a.X + Math.CopySign(side, b.X - a.X), a.Y + Math.CopySign(side, b.Y - a.Y));
        }
        return new NormalizedPoint(b.X / w, b.Y / h).Clamped();
    }

    // ---- In-place text -----------------------------------------------------

    public double EditorLeft => _editorPoint.X * Document.Width;
    public double EditorTop => _editorPoint.Y * Document.Height;
    public double EditorFontSize => Math.Max(8, Size * Document.Height * Annotation.TextScale);
    public Brush EditorBrush => Color.Brush;
    public FontWeight EditorWeight => Bold ? FontWeights.Bold : FontWeights.Normal;

    private void StartTextEdit(Annotation? existing, NormalizedPoint point)
    {
        _editingId = existing?.Id;
        _editorPoint = point;
        if (existing is not null)
            CopyStyleFrom(existing);
        EditorText = existing?.Text ?? "";
        OnPropertyChanged(nameof(EditorLeft));
        OnPropertyChanged(nameof(EditorTop));
        OnPropertyChanged(nameof(EditorFontSize));
        IsEditingText = true;
        Redraw(); // hides the mark being edited so it isn't drawn twice
    }

    /// <summary>Keeps what was typed. Empty text removes an existing mark or adds nothing.</summary>
    public void CommitText()
    {
        if (!IsEditingText)
            return;
        IsEditingText = false;
        var text = EditorText.Trim();
        if (Document.Find(_editingId) is { } existing)
        {
            if (text.Length == 0)
            {
                SelectedId = null;
                _history.Do("text delete", Document.Remove(existing.Id));
            }
            else
                Apply("text edit", existing with { Text = text, Color = Color.Hex, Size = Size, Bold = Bold });
        }
        else if (text.Length > 0)
        {
            _history.Do("text", Document.Add(new Annotation(AnnotationTool.Text, [_editorPoint], Color.Hex, Size, text) { Bold = Bold }));
        }
        _editingId = null;
        Redraw();
    }

    public void CancelText()
    {
        if (!IsEditingText)
            return;
        IsEditingText = false;
        _editingId = null;
        Redraw();
    }

    // ---- Keyboard actions (called by the view) ---------------------------

    /// <summary>Arrow keys: move the selected mark by whole pixels.</summary>
    public void Nudge(int dx, int dy)
    {
        if (SelectedId is { } id)
            _history.Do("move", Document.Move(id, dx / (double)Document.Width, dy / (double)Document.Height), $"nudge:{id}");
    }

    /// <summary>Enter: finish a crop.</summary>
    public void Confirm()
    {
        if (PendingCrop is not null)
            ApplyCrop();
    }

    /// <summary>Esc: cancel the crop, else drop the selection.</summary>
    public void Escape()
    {
        if (PendingCrop is not null)
        {
            PendingCrop = null;
            Message = "";
        }
        else
            SelectedId = null;
    }

    // ---- Commands -----------------------------------------------------------

    [RelayCommand]
    private void SetTool(MarkupTool tool) => Tool = tool;

    [RelayCommand]
    private void SetColor(AnnotationColor color) => Color = color;

    [RelayCommand]
    private void SetBlurStrength(string strength) => BlurStrength = int.Parse(strength, CultureInfo.InvariantCulture);

    [RelayCommand]
    private void ApplyCustomColor()
    {
        var hex = CustomColor.Trim().TrimStart('#');
        if (hex.Length == 6 && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            Color = new AnnotationColor("Custom", hex.ToUpperInvariant());
        else
            Message = "Type a color like FF8800 (six characters, using 0 to 9 and A to F).";
    }

    [RelayCommand]
    private void DeleteSelected()
    {
        if (SelectedId is not { } id)
            return;
        SelectedId = null;
        _history.Do("delete", Document.Remove(id));
    }

    [RelayCommand]
    private void ApplyCrop()
    {
        if (PendingCrop is not { } crop)
            return;
        PendingCrop = null;
        SelectedId = null;
        _history.Do("crop", Document.CropTo(crop));
        Message = "";
        Tool = MarkupTool.Select;
        FitRequested?.Invoke();
    }

    [RelayCommand]
    private void CancelCrop() => Escape();

    [RelayCommand]
    private void RotateLeft() => Rotate(-1);

    [RelayCommand]
    private void RotateRight() => Rotate(1);

    private void Rotate(int quarters)
    {
        CommitText();
        PendingCrop = null;
        _history.Do("rotate", Document.Rotate(quarters));
        FitRequested?.Invoke();
    }

    [RelayCommand]
    private void Undo()
    {
        CancelText();
        var before = Document;
        if (_history.Undo())
            AfterJump(before);
    }

    [RelayCommand]
    private void Redo()
    {
        CancelText();
        var before = Document;
        if (_history.Redo())
            AfterJump(before);
    }

    private void AfterJump(ScreenshotDocument before)
    {
        if (Selected is null)
            SelectedId = null;
        // Refit only when the picture's shape changed (an undone or redone crop or turn).
        // Undoing an ordinary mark keeps the user's zoom and scroll position.
        if (before.Rotation != Document.Rotation || before.Crop != Document.Crop)
            FitRequested?.Invoke();
    }

    [RelayCommand]
    private void ZoomIn() => Zoom = Math.Min(8, Zoom * 1.25);

    [RelayCommand]
    private void ZoomOut() => Zoom = Math.Max(0.05, Zoom / 1.25);

    [RelayCommand]
    private void ActualSize() => Zoom = 1;

    [RelayCommand]
    private void Fit() => FitRequested?.Invoke();

    /// <summary>Saves "&lt;name&gt; (annotated)" next to the original and adds it to the Library.</summary>
    [RelayCommand]
    private async Task SaveCopy()
    {
        CommitText();
        if (!HasChanges)
        {
            Message = "Nothing to save yet. Draw something first.";
            return;
        }
        var path = Annotation.CopyPath(_original.FilePath);
        if (await WriteAsync(path) is { } size)
        {
            await AddToLibraryAsync(path, size);
            Message = $"Saved as {Path.GetFileName(path)}. The original is unchanged.";
        }
    }

    /// <summary>Saves anywhere, as PNG or JPEG. Refuses the original's own path.</summary>
    [RelayCommand]
    private async Task SaveAs()
    {
        CommitText();
        if (_renderer is null)
            return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Save a copy",
            Filter = "PNG image|*.png|JPEG image|*.jpg",
            FilterIndex = IsJpeg(_original.FilePath) ? 2 : 1,
            FileName = Path.GetFileNameWithoutExtension(Annotation.CopyPath(_original.FilePath)),
            InitialDirectory = Path.GetDirectoryName(_original.FilePath),
            AddExtension = true,
        };
        if (dialog.ShowDialog(Application.Current.MainWindow) != true)
            return;
        var path = Path.GetFullPath(dialog.FileName);
        if (string.Equals(path, Path.GetFullPath(_original.FilePath), StringComparison.OrdinalIgnoreCase))
        {
            Message = "That's the original screenshot. Pick another name so it stays as it is.";
            return;
        }
        if (await WriteAsync(path) is { } size)
        {
            var root = Path.GetFullPath(_services.LibraryRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var inLibrary = path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            if (inLibrary)
                await AddToLibraryAsync(path, size);
            Message = inLibrary ? $"Saved as {Path.GetFileName(path)}." : $"Saved to {path}. It's outside your library, so it won't show in ClipForge.";
        }
    }

    [RelayCommand]
    private void CopyImage()
    {
        CommitText();
        if (_renderer is null)
            return;
        try
        {
            Clipboard.SetImage(_renderer.Render(Document));
            Message = "Copied. Paste it anywhere.";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Message = "Another app is using the clipboard. Try again in a moment.";
        }
    }

    /// <summary>
    /// Renders and encodes on the UI thread (WPF bitmaps and encoders belong
    /// to the thread that made them), then writes the bytes on the thread
    /// pool under a temporary name and renames, so a failed or interrupted
    /// save never leaves a half-written file under the real name.
    /// </summary>
    private async Task<(int Width, int Height)?> WriteAsync(string path)
    {
        if (_renderer is null)
            return null;
        try
        {
            var image = _renderer.Render(Document);
            BitmapEncoder encoder = IsJpeg(path)
                ? new JpegBitmapEncoder { QualityLevel = Math.Clamp(_services.Settings.Screenshots.JpegQuality, 1, 100) }
                : new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            byte[] bytes;
            using (var memory = new MemoryStream())
            {
                encoder.Save(memory);
                bytes = memory.ToArray();
            }
            var temporary = path + ".tmp";
            await Task.Run(() =>
            {
                File.WriteAllBytes(temporary, bytes);
                File.Move(temporary, path, overwrite: true); // only an existing file the user chose in Save as… is replaced
            });
            _saved = Document;
            OnPropertyChanged(nameof(HasChanges));
            return (image.PixelWidth, image.PixelHeight);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Message = "Couldn't save: " + ex.Message;
            return null;
        }
    }

    private async Task AddToLibraryAsync(string path, (int Width, int Height) size)
    {
        await _services.Library.AddAsync(new FinishedFile(path, ClipKind.Screenshot)
        {
            Game = _original.Game,
            CreatedUtc = DateTime.UtcNow,
            Width = size.Width,
            Height = size.Height,
            ParentId = _original.Id,
        });
        _services.NotifyLibraryChanged();
    }

    // ---- Plumbing -----------------------------------------------------------

    private void OnHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoTip));
        OnPropertyChanged(nameof(RedoTip));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(ImageWidth));
        OnPropertyChanged(nameof(ImageHeight));
        OnPropertyChanged(nameof(SizeText));
        NotifyOptions();
        Redraw();
    }

    private void Redraw()
    {
        if (_renderer is null)
            return;
        var marks = _drawing is null ? Document.Marks : Document.Marks.Append(_drawing);
        var image = new DrawingImage(_renderer.Build(Document, marks, SelectedId, IsEditingText ? _editingId : null, PendingCrop, Zoom));
        image.Freeze();
        Picture = image;
    }

    private static AnnotationTool ToMarkTool(MarkupTool tool) => tool switch
    {
        MarkupTool.Line => AnnotationTool.Line,
        MarkupTool.Box => AnnotationTool.Box,
        MarkupTool.Ellipse => AnnotationTool.Ellipse,
        MarkupTool.Pen => AnnotationTool.Pen,
        MarkupTool.Highlighter => AnnotationTool.Highlighter,
        MarkupTool.Text => AnnotationTool.Text,
        MarkupTool.Blur => AnnotationTool.Blur,
        _ => AnnotationTool.Arrow,
    };

    /// <summary>Lower-case names for undo tips: "Undo arrow".</summary>
    private static string Label(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Ellipse => "circle",
        AnnotationTool.Highlighter => "highlight",
        _ => tool.ToString().ToLowerInvariant(),
    };

    private static bool IsJpeg(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg";

    private static BitmapSource? Load(string path)
    {
        try
        {
            // OnLoad reads the whole file now, so the original isn't kept locked while it is open for markup.
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException or UnauthorizedAccessException or FileFormatException)
        {
            return null;
        }
    }
}
