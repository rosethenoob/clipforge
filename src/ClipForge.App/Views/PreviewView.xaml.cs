using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.ViewModels;
using ClipForge.Core.Settings;

namespace ClipForge.App.Views;

/// <remarks>
/// MOUSE: the area around the picture handles every press itself instead of each overlay's box. Where boxes overlap,
/// a press picks the topmost one, and clicking the same spot again picks the next one below. A box on top would
/// otherwise swallow every click meant for the one under it.
///
/// KEYS: shortcuts are handled on the window, so they work right after the page opens and after the focused overlay
/// was removed. <see cref="TakesKeys"/> keeps them away from controls that need the keys themselves.
/// </remarks>
public partial class PreviewView : UserControl
{
    /// <summary>Distance in pixels for one press of an arrow key on an overlay.</summary>
    private const double KeyStep = 1;
    private const double LargeKeyStep = 10;
    /// <summary>Percent of the picture's height for one press of + or -.</summary>
    private const double SizeStep = 1;
    private const double LargeSizeStep = 5;
    /// <summary>Two clicks this close together are on the same spot.</summary>
    private const double SameSpot = 4;

    private Window? _window;

    // One press on the picture, from button down to button up.
    private Point _pressedAt;
    private Point? _lastClick;
    private InputOverlaySettings? _dragStart;
    private bool _dragging;
    private bool _pickNextOnRelease;

    public PreviewView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            _window = Window.GetWindow(this);
            if (_window is not null)
            {
                _window.StateChanged += OnWindowStateChanged;
                _window.KeyDown += OnWindowKeyDown;
            }
            ReportShown();
        };
        Unloaded += (_, _) =>
        {
            if (_window is not null)
            {
                _window.StateChanged -= OnWindowStateChanged;
                _window.KeyDown -= OnWindowKeyDown;
            }
            _window = null;
        };
        // Covers the tray: a hidden window hides its content, but a minimized one doesn't, hence StateChanged.
        IsVisibleChanged += (_, _) => ReportShown();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => ReportShown();

    private void ReportShown()
    {
        if (_window is not null && DataContext is PreviewViewModel preview)
            preview.SetWindowShown(_window.IsVisible && _window.WindowState != WindowState.Minimized);
    }

    private InputOverlaysViewModel? Overlays => (DataContext as PreviewViewModel)?.Overlays;

    private void OnPictureSizeChanged(object sender, SizeChangedEventArgs e) => Overlays?.SetPictureSize(e.NewSize.Width, e.NewSize.Height);

    // Reached with Tab. A press on the picture focuses the whole area instead.
    private void OnBoxFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (Overlays is { } overlays)
            overlays.Selected = (InputOverlayItem)((FrameworkElement)sender).DataContext;
    }

    // ---- Mouse on the picture ---------------------------------------------

    private void OnPicturePressed(object sender, MouseButtonEventArgs e)
    {
        PictureArea.Focus();
        Press(e.GetPosition(BoxLayer));
        PictureArea.CaptureMouse();
        e.Handled = true;
    }

    private void OnPictureDragged(object sender, MouseEventArgs e)
    {
        if (PictureArea.IsMouseCaptured)
            Drag(e.GetPosition(BoxLayer));
    }

    private void OnPictureReleased(object sender, MouseButtonEventArgs e)
    {
        if (!PictureArea.IsMouseCaptured)
            return;
        Release();
        PictureArea.ReleaseMouseCapture();
    }

    private void OnPictureCaptureLost(object sender, MouseEventArgs e) => _dragStart = null;

    private void OnPictureRightPressed(object sender, MouseButtonEventArgs e)
    {
        PictureArea.Focus();
        if (Overlays is not { } overlays)
            return;
        var at = e.GetPosition(BoxLayer);
        var under = overlays.ItemsAt(at.X, at.Y);
        // The menu belongs to the selected overlay if that's under the pointer, even below others.
        if (overlays.Selected is null || !under.Contains(overlays.Selected))
            overlays.Selected = under.Count > 0 ? under[0] : null;
    }

    // Internal so the UI checks can press, drag and release without moving the real pointer.

    internal void Press(Point at)
    {
        if (Overlays is not { } overlays)
            return;
        var under = overlays.ItemsAt(at.X, at.Y);
        _pickNextOnRelease = _lastClick is { } last && (last - at).Length <= SameSpot && overlays.Selected is { } selected && under.Contains(selected);
        if (!_pickNextOnRelease)
            overlays.Selected = under.Count > 0 ? under[0] : null;
        _pressedAt = at;
        _dragging = false;
        _dragStart = overlays.Selected?.Settings;
        overlays.BeginChange();
    }

    internal void Drag(Point to)
    {
        if (_dragStart is null || Overlays is not { Selected: { } selected } overlays)
            return;
        var moved = to - _pressedAt;
        if (!_dragging && Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return; // a click with a slightly unsteady hand
        _dragging = true;
        if (selected.Locked)
            overlays.TellLocked();
        else
            selected.MoveFrom(_dragStart, moved.X, moved.Y);
    }

    internal void Release()
    {
        _lastClick = _dragging ? null : _pressedAt;
        if (!_dragging && _pickNextOnRelease && Overlays is { Selected: { } selected } overlays)
        {
            var under = overlays.ItemsAt(_pressedAt.X, _pressedAt.Y).ToList();
            overlays.Selected = under[(under.IndexOf(selected) + 1) % under.Count];
        }
        _dragStart = null;
        Overlays?.BeginChange();
    }

    private void OnResizeStarted(object sender, DragStartedEventArgs e) => Overlays?.BeginChange();

    private void OnResizeDelta(object sender, DragDeltaEventArgs e)
    {
        var corner = ((string)((FrameworkElement)sender).Tag).Split(',');
        Overlays?.Selected?.DragCorner(corner[0] == "-1" ? -1 : 1, corner[1] == "-1" ? -1 : 1, e.HorizontalChange, e.VerticalChange);
    }

    // ---- Keys -------------------------------------------------------------

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || !IsVisible || Overlays is not { IsPicking: false } overlays || TakesKeys(Keyboard.FocusedElement))
            return;
        e.Handled = HandleKey(overlays, e.Key, Keyboard.Modifiers, PictureArea.IsKeyboardFocusWithin);
    }

    /// <summary>Typing, or picking an entry by its first letter.</summary>
    private static bool TakesKeys(IInputElement? focused) => focused is TextBoxBase or PasswordBox or ComboBox or ComboBoxItem;

    /// <param name="onPicture">The arrow keys only move overlays then. Everywhere else they move the focus, or a slider.</param>
    internal static bool HandleKey(InputOverlaysViewModel overlays, Key key, ModifierKeys modifiers, bool onPicture)
    {
        if (overlays.Selected is { } selected && modifiers is ModifierKeys.None or ModifierKeys.Shift && MoveOrResize(overlays, selected, key, modifiers == ModifierKeys.Shift, onPicture))
            return true;
        ICommand? command = (modifiers, key) switch
        {
            (ModifierKeys.Control, Key.Z) => overlays.UndoCommand,
            (ModifierKeys.Control, Key.Y) or (ModifierKeys.Control | ModifierKeys.Shift, Key.Z) => overlays.RedoCommand,
            (ModifierKeys.Control, Key.V) => overlays.PasteCommand,
            _ when !overlays.HasSelection => null,
            (ModifierKeys.Control, Key.C) => overlays.CopyCommand,
            (ModifierKeys.Control, Key.X) => overlays.CutCommand,
            (ModifierKeys.Control, Key.D) => overlays.DuplicateCommand,
            (ModifierKeys.Control, Key.L) => overlays.ToggleLockCommand,
            (ModifierKeys.None, Key.H) => overlays.ToggleShownCommand,
            (ModifierKeys.None, Key.Delete) => overlays.RemoveSelectedCommand,
            (ModifierKeys.None, Key.Escape) => overlays.DeselectCommand,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
            return false;
        command.Execute(null);
        return true;
    }

    private static bool MoveOrResize(InputOverlaysViewModel overlays, InputOverlayItem selected, Key key, bool large, bool onPicture)
    {
        var step = large ? LargeKeyStep : KeyStep;
        var (dx, dy) = !onPicture ? (0d, 0d) : key switch
        {
            Key.Left => (-step, 0d),
            Key.Right => (step, 0d),
            Key.Up => (0d, -step),
            Key.Down => (0d, step),
            _ => (0d, 0d),
        };
        var resize = (large ? LargeSizeStep : SizeStep) * key switch
        {
            Key.Add or Key.OemPlus => 1,
            Key.Subtract or Key.OemMinus => -1,
            _ => 0,
        };
        if (dx == 0 && dy == 0 && resize == 0)
            return false;
        if (selected.Locked)
            overlays.TellLocked();
        else if (resize != 0)
            selected.SizePercent += resize;
        else
            selected.MoveBy(dx, dy);
        return true;
    }

    // ---- The Plugins panel ------------------------------------------------

    // A list keeps its selection when the selected row is clicked. Here that click clears it.
    private void OnListPressed(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source || ItemsControl.ContainerFromElement(OverlayList, source) is not ListBoxItem { IsSelected: true } row)
            return;
        for (var element = source; element is Visual && element != row; element = VisualTreeHelper.GetParent(element))
        {
            if (element is ButtonBase)
                return; // the row's own buttons and its check box
        }
        Overlays?.DeselectCommand.Execute(null);
        e.Handled = true;
    }

    // Hovering shows the list too. The click is for keyboards and for people who press the button.
    private void OnShortcutsClicked(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).ToolTip is ToolTip tip)
        {
            tip.PlacementTarget = (Button)sender;
            tip.StaysOpen = false;
            tip.IsOpen = true;
        }
    }

    private void OnControllersOpened(object sender, EventArgs e) => Overlays?.RefreshControllersCommand.Execute(null);

    // A click picks right away. Moving through the list with the arrow keys mustn't, so that waits for Enter.
    private void OnPresetClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(PresetList, source) is ListBoxItem { DataContext: OverlayPresetRow row })
            Overlays?.PickCommand.Execute(row);
    }

    private void OnPresetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && PresetList.SelectedItem is OverlayPresetRow row)
        {
            Overlays?.PickCommand.Execute(row);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Overlays?.CancelPickingCommand.Execute(null);
            e.Handled = true;
        }
    }
}
