using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ClipForge.App.Services;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

/// <summary>
/// Code-behind handles only what XAML binding can't: choosing what the
/// player opens for the selected clip, ListBox multi-selection, and dragging files out.
/// </summary>
public partial class LibraryView : UserControl
{
    private LibraryViewModel? _viewModel;
    private (string Id, string Path, ClipForge.Core.Library.ClipStatus Status)? _loaded;

    /// <summary>Finds or makes the file the player opens for the selected clip, and converts it when Windows can't play it.</summary>
    private PlaybackLoader? _loader;

    public LibraryView()
    {
        InitializeComponent();
        // Leaving the page ends a conversion; coming back to the same page object loads the clip again.
        Unloaded += (_, _) =>
        {
            _loaded = null;
            _loader?.Clear();
        };
        Loaded += (_, _) =>
        {
            if (_loaded is null)
                LoadSelected();
        };
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, e) => DetailsColumn.Width = new GridLength(s_detailsWidth ?? AutoDetailsWidth(e.NewSize.Width));
    }

    /// <summary>The width the user dragged the details panel to, for this run. Null = follow the window.</summary>
    private static double? s_detailsWidth;

    /// <summary>Narrow enough at the smallest window for two columns of cards, roomier for the player on wide ones.</summary>
    private static double AutoDetailsWidth(double pageWidth) => pageWidth switch { < 1000 => 330, > 1400 => 520, _ => 420 };

    private void OnDetailsResized(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e) => s_detailsWidth = DetailsColumn.ActualWidth;

    /// <summary>The same menu as a right-click on the clip, opened below the button.</summary>
    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
            _viewModel.Transcript.SeekRequested -= OnSeekRequested;
            _viewModel.SelectionRestored -= OnSelectionRestored;
            _loader!.Changed -= ShowLoader;
            _loader.Clear();
            _loader = null;
            Player.Loader = null;
        }
        _viewModel = DataContext as LibraryViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
            _viewModel.Transcript.SeekRequested += OnSeekRequested;
            _viewModel.SelectionRestored += OnSelectionRestored;
            _loader = new PlaybackLoader(_viewModel.Playable, _viewModel.Log, Playback.FlyleafEngine.IsAvailable);
            _loader.Changed += ShowLoader;
            Player.Loader = _loader;
            LoadSelected();
        }
    }

    /// <summary>A transcript line was clicked: jump there and play (the copy may still be loading; then it just starts there).</summary>
    private void OnSeekRequested(double seconds) => Player.SeekTo(seconds, play: true);

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibraryViewModel.Selected))
            LoadSelected();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            if (_restoringSelection)
                return;
            _viewModel.MultiSelection = Items.SelectedItems.Cast<ClipItemViewModel>().ToList();
            if (_viewModel.HasSeveral)
                Player.Pause(); // it's hidden now
        }
    }

    private bool _restoringSelection;

    private void OnSelectionRestored(System.Collections.Generic.IReadOnlyList<ClipItemViewModel> items)
    {
        _restoringSelection = true; // one change for the view model, not one per item
        try
        {
            foreach (var item in items.Where(i => !Items.SelectedItems.Contains(i)))
                Items.SelectedItems.Add(item);
        }
        finally
        {
            _restoringSelection = false;
        }
        _viewModel!.MultiSelection = items.ToList();
    }

    private void OnSmallerCopyClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not MenuItem { DataContext: SizeChoice choice } || sender is not MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } })
            return;
        var megabytes = choice.Megabytes ?? Services.Dialogs.AskNumber("Make a smaller copy", "The most it may be, in MB. Discord's free limit is 10 MB.",
            "Make the copy", 8, 1, 4000, "Size in MB");
        if (megabytes is { } size)
            _viewModel?.MakeCopy(target.DataContext as ClipItemViewModel, size);
    }

    private void OnTrimStartClick(object sender, RoutedEventArgs e) => _viewModel?.SetTrimStart(Player.CurrentSeconds);

    private void OnTrimEndClick(object sender, RoutedEventArgs e) => _viewModel?.SetTrimEnd(Player.CurrentSeconds);

    private void OnGifClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem { DataContext: ClipForge.Core.Media.GifSize size } && sender is MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } })
            _viewModel?.MakeGif(target.DataContext as ClipItemViewModel, size);
    }

    private void LoadSelected()
    {
        // A library refresh (a clip saved in the background, a rename) re-creates the items;
        // the same clip coming back mustn't restart what's playing.
        var key = _viewModel?.Selected is { } current ? (current.Id, current.Record.FilePath, current.Record.Status) : default((string, string, ClipForge.Core.Library.ClipStatus)?);
        if (key is not null && key == _loaded)
            return;
        _loaded = key;
        _loader?.Clear();
        Player.Source = null;
        Player.Status = "";
        var item = _viewModel?.Selected;
        Player.Still = item is null ? null : item.IsVideo ? item.Thumbnail : Formatting.Thumbnail(item.Record.FilePath, 1280);
        if (item is null)
            return;
        if (item.IsMissing)
        {
            Player.Status = "File not found";
            return;
        }
        if (!item.IsVideo)
            return; // screenshots: the still is the whole thing
        Player.FrameRate = item.Record.Fps;
        // Flyleaf plays the file itself. Without it, multi-track clips play from a one-track copy (Windows plays
        // multi-track MP4s silently) and AV1 from a converted one; see PlaybackLoader. The next selection clears the loader, so a late copy isn't opened.
        _ = _loader!.LoadAsync(new PlaybackRequest(item.Record.FilePath, item.Record.VideoCodec, item.Record.AudioTracks, item.Record.DurationSeconds));
    }

    private void ShowLoader()
    {
        if (_loader is not { Step: not PlaybackStep.Idle } loader)
            return;
        Player.Status = loader.Message;
        if (Player.Source != loader.File)
            Player.Source = loader.File;
    }

    /// <summary>Double-click plays a video right here; screenshots open in the default app as before.</summary>
    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewModel?.Selected is not { } item)
            return;
        if (item.IsVideo && !item.IsMissing)
            Player.Play();
        else
            _viewModel.OpenExternallyCommand.Execute(item);
    }

    // ---- Dragging files out ------------------------------------------------

    private static readonly TimeSpan MaxDragWait = TimeSpan.FromSeconds(3);

    private Point _pressedAt;
    private ClipItemViewModel? _pressed;
    // A press on one of several selected clips. The list would select just that one right away, and only it could
    // be dragged, so that waits until the button comes up without a drag (as in File Explorer).
    private bool _selectOnRelease;

    private void OnItemPressed(object sender, MouseButtonEventArgs e)
    {
        _pressedAt = e.GetPosition(Items);
        _pressed = ItemAt(e.OriginalSource);
        _selectOnRelease = _pressed is not null && Keyboard.Modifiers == ModifierKeys.None &&
            Items.SelectedItems.Count > 1 && Items.SelectedItems.Contains(_pressed);
        if (_selectOnRelease)
            e.Handled = true;
    }

    private void OnItemReleased(object sender, MouseButtonEventArgs e)
    {
        if (_selectOnRelease && _pressed is not null && ReferenceEquals(ItemAt(e.OriginalSource), _pressed))
        {
            Items.SelectedItems.Clear();
            Items.SelectedItem = _pressed;
            (Items.ItemContainerGenerator.ContainerFromItem(_pressed) as ListBoxItem)?.Focus();
        }
        _pressed = null;
        _selectOnRelease = false;
    }

    private async void OnItemDragged(object sender, MouseEventArgs e)
    {
        if (_pressed is not { } pressed || e.LeftButton != MouseButtonState.Pressed)
            return;
        var moved = e.GetPosition(Items) - _pressedAt;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _pressed = null;
        _selectOnRelease = false;
        var clips = Items.SelectedItems.Contains(pressed) ? Items.SelectedItems.Cast<ClipItemViewModel>() : [pressed];
        var dragged = clips.Where(c => File.Exists(c.Record.FilePath)).ToList();
        if (dragged.Count == 0 || _viewModel is not { } viewModel)
            return;
        Items.ReleaseMouseCapture(); // the list captured it to select while dragging
        // Selecting a clip already makes its one-track copy for the player, so this is normally done at once.
        var ready = viewModel.GetShareFilesAsync(dragged);
        if (!ready.IsCompleted)
        {
            Mouse.OverrideCursor = Cursors.AppStarting;
            await Task.WhenAny(ready, Task.Delay(MaxDragWait));
            Mouse.OverrideCursor = null;
            if (Mouse.LeftButton != MouseButtonState.Pressed)
                return; // let go while it was being made; the next drag starts right away
        }
        // Too slow: the original has every track, but that beats a drag that does nothing.
        var files = ready.IsCompletedSuccessfully ? ready.Result : dragged.Select(c => c.Record.FilePath).ToArray();
        try
        {
            // Copy only. Allowing a move would let File Explorer take the original out of the library.
            DragDrop.DoDragDrop(Items, new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy);
        }
        catch (ExternalException)
        {
            // The app it was dropped on failed. Nothing happened to the files.
        }
    }

    /// <summary>The clip under the mouse, or null for the scroll bar and empty space.</summary>
    private ClipItemViewModel? ItemAt(object source)
    {
        var element = source as DependencyObject;
        while (element is not null and not ListBoxItem && element != Items)
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return (element as ListBoxItem)?.DataContext as ClipItemViewModel;
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null)
            return;
        switch (e.Key)
        {
            case Key.Delete:
                // Shift+Delete skips the Recycle Bin, as in File Explorer. Both ask first.
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    _viewModel.DeletePermanentlyCommand.Execute(null);
                else
                    _viewModel.DeleteCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space:
                Player.TogglePlay();
                e.Handled = true;
                break;
            case Key.C when Keyboard.Modifiers == ModifierKeys.Control:
                _viewModel.CopyFileCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.None:
                _viewModel.ToggleFavoriteCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }
}
