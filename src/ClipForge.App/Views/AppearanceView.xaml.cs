using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ClipForge.App.ViewModels;

namespace ClipForge.App.Views;

public partial class AppearanceView : UserControl
{
    private AppearanceViewModel? _viewModel;

    public AppearanceView()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Watch(e.NewValue as AppearanceViewModel);
        Unloaded += (_, _) => Watch(null); // the view model outlives this page, and would keep it in memory
    }

    private void Watch(AppearanceViewModel? viewModel)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelChanged;
        _viewModel = viewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not { FocusCurrent: true } viewModel)
            return;
        viewModel.FocusCurrent = false;
        Dispatcher.BeginInvoke(() => FindCurrent(ThemeList)?.Focus(), DispatcherPriority.Input);
    }

    private static Button? FindCurrent(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child is Button { DataContext: ThemeCard { IsCurrent: true } } button ? button : FindCurrent(child)) is { } found)
                return found;
        }
        return null;
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AppearanceViewModel.IsEditing) || _viewModel is not { IsEditing: true })
            return;
        // It opens below the themes, mostly off the bottom of the window.
        Dispatcher.BeginInvoke(() =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
            EditorPanel.UpdateLayout();
            EditorPanel.BringIntoView(); // last: focusing a box scrolls just far enough to show that box
        }, DispatcherPriority.Loaded);
    }

    // The sliders belong to the selected color, so typing a code has to select its row.
    private void OnHexFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_viewModel is not null && ((FrameworkElement)sender).DataContext is ThemeColorPart part)
            _viewModel.SelectedPart = part;
    }
}
