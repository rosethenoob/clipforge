using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ClipForge.App.ViewModels;
using ClipForge.Core.Library;

namespace ClipForge.App.Views;

/// <summary>
/// The Mark up page. The start screen is plain bindings; code-behind does only
/// view work for the open picture: turning mouse positions into 0..1 image
/// points, zoom and pan of the scroll viewer, and mapping keys to view-model
/// actions.
/// </summary>
/// <remarks>
/// The page view is recreated each time the page is shown (the shell swaps
/// views through data templates) and the open picture can change underneath
/// it, so the view-model hooks are attached on <see cref="FrameworkElement.DataContextChanged"/>
/// of the editor part and detached on unload.
/// </remarks>
public partial class MarkupView : UserControl
{
    private AnnotateViewModel? _viewModel;
    private bool _spaceHeld;
    private Point? _panStart;
    private (double X, double Y) _panOffset;

    public MarkupView()
    {
        InitializeComponent();
        EditorRoot.DataContextChanged += (_, e) => Attach(e.NewValue as AnnotateViewModel);
        Loaded += (_, _) => Attach(EditorRoot.DataContext as AnnotateViewModel);
        Unloaded += (_, _) => Attach(null);
        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key == Key.Space)
                _spaceHeld = false;
        };
    }

    private void Attach(AnnotateViewModel? viewModel)
    {
        if (ReferenceEquals(viewModel, _viewModel))
            return;
        if (_viewModel is not null)
        {
            _viewModel.FitRequested -= OnFitRequested;
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }
        _viewModel = viewModel;
        if (viewModel is null)
            return;
        viewModel.FitRequested += OnFitRequested;
        viewModel.PropertyChanged += OnViewModelChanged;
        // After layout, so the scroll viewer knows its size; then take focus so the tool keys work at once.
        Dispatcher.BeginInvoke(() =>
        {
            FitToWindow();
            Scroller.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void OnFitRequested() => Dispatcher.BeginInvoke(FitToWindow, DispatcherPriority.Loaded);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AnnotateViewModel.IsEditingText) || _viewModel is null)
            return;
        if (_viewModel.IsEditingText)
        {
            // After layout, so the box is visible and positioned before it takes focus.
            Dispatcher.BeginInvoke(() =>
            {
                TextEditor.Focus();
                TextEditor.CaretIndex = TextEditor.Text.Length;
            }, DispatcherPriority.Input);
        }
        else if (TextEditor.IsKeyboardFocusWithin)
            Scroller.Focus();
    }

    // ---- Pointer ------------------------------------------------------------

    // Surface is sized to the image in image pixels (zoom is a transform on top), so a
    // position over it divided by its size is the 0..1 image point the model uses.
    private NormalizedPoint At(MouseEventArgs e)
    {
        var position = e.GetPosition(Surface);
        return new NormalizedPoint(position.X / Math.Max(1, Surface.ActualWidth), position.Y / Math.Max(1, Surface.ActualHeight));
    }

    private static bool Shift => Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel is null || _spaceHeld || e.OriginalSource is TextBox)
            return;
        Scroller.Focus();
        Surface.CaptureMouse();
        _viewModel.PointerDown(At(e), Shift, e.ClickCount);
        e.Handled = true;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && Surface.IsMouseCaptured)
            _viewModel?.PointerMove(At(e), Shift);
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!Surface.IsMouseCaptured)
            return;
        Surface.ReleaseMouseCapture();
        _viewModel?.PointerUp();
    }

    // ---- Zoom and pan -------------------------------------------------------

    private void FitToWindow()
    {
        if (_viewModel is null || Scroller.ViewportWidth <= 0 || _viewModel.ImageWidth <= 0)
            return;
        // Never upscale past 100 % on fit: small screenshots should look sharp, not blown up.
        var margin = Surface.Margin.Left * 2 + 8;
        var zoom = Math.Min((Scroller.ViewportWidth - margin) / _viewModel.ImageWidth, (Scroller.ViewportHeight - margin) / _viewModel.ImageHeight);
        _viewModel.Zoom = Math.Clamp(zoom, 0.05, 1);
    }

    /// <summary>Ctrl+wheel zooms around the mouse, so the point under it stays put.</summary>
    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (_viewModel is null || !Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            return;
        e.Handled = true;
        var before = e.GetPosition(Surface);
        var mouse = e.GetPosition(Scroller);
        _viewModel.Zoom = Math.Clamp(_viewModel.Zoom * (e.Delta > 0 ? 1.15 : 1 / 1.15), 0.05, 8);
        Scroller.UpdateLayout();
        var after = Surface.TranslatePoint(before, Scroller);
        Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset + after.X - mouse.X);
        Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset + after.Y - mouse.Y);
    }

    // Space+drag or middle-drag pans. Preview handlers so they win over drawing.
    private void OnScrollerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Middle || (e.ChangedButton == MouseButton.Left && _spaceHeld))
        {
            _panStart = e.GetPosition(Scroller);
            _panOffset = (Scroller.HorizontalOffset, Scroller.VerticalOffset);
            Scroller.CaptureMouse();
            Cursor = Cursors.SizeAll;
            e.Handled = true;
        }
    }

    private void OnScrollerMouseMove(object sender, MouseEventArgs e)
    {
        if (_panStart is not { } start)
            return;
        var now = e.GetPosition(Scroller);
        Scroller.ScrollToHorizontalOffset(_panOffset.X - (now.X - start.X));
        Scroller.ScrollToVerticalOffset(_panOffset.Y - (now.Y - start.Y));
        e.Handled = true;
    }

    private void OnScrollerMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_panStart is null)
            return;
        _panStart = null;
        Scroller.ReleaseMouseCapture();
        Cursor = null;
        e.Handled = true;
    }

    // ---- Keyboard -----------------------------------------------------------

    private static readonly (Key Key, MarkupTool Tool)[] ToolKeys =
    [
        (Key.V, MarkupTool.Select), (Key.A, MarkupTool.Arrow), (Key.L, MarkupTool.Line), (Key.R, MarkupTool.Box),
        (Key.O, MarkupTool.Ellipse), (Key.P, MarkupTool.Pen), (Key.H, MarkupTool.Highlighter), (Key.T, MarkupTool.Text),
        (Key.B, MarkupTool.Blur), (Key.C, MarkupTool.Crop),
    ];

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
            return; // start screen: ordinary keyboard navigation
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        // Text boxes (the in-place editor, the colour box) keep their own keys, Ctrl+Z included.
        if (Keyboard.FocusedElement is TextBox)
        {
            if (ctrl && e.Key == Key.S)
            {
                _viewModel.SaveCopyCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        e.Handled = true;
        switch (e.Key)
        {
            case Key.Z when ctrl && Shift:
            case Key.Y when ctrl:
                _viewModel.RedoCommand.Execute(null);
                break;
            case Key.Z when ctrl:
                _viewModel.UndoCommand.Execute(null);
                break;
            case Key.S when ctrl:
                _viewModel.SaveCopyCommand.Execute(null);
                break;
            case Key.C when ctrl:
                _viewModel.CopyImageCommand.Execute(null);
                break;
            case Key.D0 or Key.NumPad0 when ctrl:
                FitToWindow();
                break;
            case Key.D1 or Key.NumPad1 when ctrl:
                _viewModel.ActualSizeCommand.Execute(null);
                break;
            case Key.OemPlus or Key.Add when ctrl:
                _viewModel.ZoomInCommand.Execute(null);
                break;
            case Key.OemMinus or Key.Subtract when ctrl:
                _viewModel.ZoomOutCommand.Execute(null);
                break;
            case Key.Delete or Key.Back:
                _viewModel.DeleteSelectedCommand.Execute(null);
                break;
            case Key.Enter:
                _viewModel.Confirm();
                break;
            case Key.Escape:
                _viewModel.Escape();
                break;
            case Key.Space:
                _spaceHeld = true;
                break;
            case Key.Left or Key.Right or Key.Up or Key.Down when _viewModel.HasSelection:
            {
                var step = Shift ? 10 : 1;
                _viewModel.Nudge(e.Key == Key.Left ? -step : e.Key == Key.Right ? step : 0, e.Key == Key.Up ? -step : e.Key == Key.Down ? step : 0);
                break;
            }
            default:
                e.Handled = false;
                if (!ctrl && Keyboard.Modifiers is ModifierKeys.None or ModifierKeys.Shift)
                {
                    foreach (var (key, tool) in ToolKeys)
                    {
                        if (key == e.Key)
                        {
                            _viewModel.Tool = tool;
                            e.Handled = true;
                        }
                    }
                }
                break;
        }
    }

    private void OnEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
            return;
        if (e.Key == Key.Enter && !Shift)
        {
            _viewModel.CommitText();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _viewModel.CancelText();
            e.Handled = true;
        }
    }

    // Clicking elsewhere (a tool, the options bar) keeps what was typed.
    private void OnEditorLostFocus(object sender, KeyboardFocusChangedEventArgs e) => _viewModel?.CommitText();
}
