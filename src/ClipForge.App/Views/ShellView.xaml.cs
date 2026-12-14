using System.Windows;
using System.Windows.Controls;
using ClipForge.App.Themes;

namespace ClipForge.App.Views;

/// <summary>Everything inside the main window: navigation and the current page.</summary>
/// <remarks>
/// Separate from MainWindow so switching layouts can build a fresh copy
/// without closing the window (see <see cref="ThemeManager"/>).
/// </remarks>
public partial class ShellView : UserControl
{
    private const double FullWidth = 200;
    private const double CompactWidth = 57; // 44 px buttons + margins + the border
    private const double SimpleWidth = 150;
    /// <summary>Below this the pages need the room more than the labels do (the Editor most of all).</summary>
    private const double AutoCompactBelow = 1100;

    /// <summary>The user's own choice, for this run. Null = decide by window width.</summary>
    private static bool? s_compactChoice;

    public ShellView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateNavigation();
        UpdateNavigation();
    }

    private void OnCollapse(object sender, RoutedEventArgs e)
    {
        s_compactChoice = !Ui.GetIsCompact(Navigation);
        var width = Navigation.ActualWidth;
        UpdateNavigation();
        UiMotion.PlayWidth(Navigation, width);
    }

    private void UpdateNavigation()
    {
        // The simple layout has no icons, so there is nothing to collapse to.
        var simple = ThemeManager.IsSimple == true;
        var compact = !simple && (s_compactChoice ?? (ActualWidth > 0 && ActualWidth < AutoCompactBelow));
        Ui.SetIsCompact(Navigation, compact);
        Navigation.Width = simple ? SimpleWidth : compact ? CompactWidth : FullWidth;
        StatusLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }
}
