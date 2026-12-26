using System.Windows;
using System.Windows.Controls;
using ClipForge.App.Services;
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

    /// <summary>The height the whole menu needs, and the height it needs without What's new.</summary>
    private const double AllItemsFitFrom = 635, MostItemsFitFrom = 578;

    /// <summary>The user's own choice, for this run. Null = decide by window width.</summary>
    private static bool? s_compactChoice;

    private static string Version { get; } = UpdateService.RunningVersion.ToString(3);

    public ShellView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateNavigation();
        // The update bar above the menu takes height without changing the size of this view.
        Navigation.SizeChanged += (_, e) => { if (e.HeightChanged) UpdateNavigation(); };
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
        // Next to the icons alone a scroll bar covers half of them. The wheel and the keyboard still scroll.
        PagesScroller.VerticalScrollBarVisibility = compact ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        // In the smallest window these would push Profiles out of view. The version number opens What's new too, and the menu
        // with labels has both.
        ChangelogButton.Visibility = compact && Navigation.ActualHeight < AllItemsFitFrom ? Visibility.Collapsed : Visibility.Visible;
        CreditsButton.Visibility = compact && Navigation.ActualHeight < MostItemsFitFrom ? Visibility.Collapsed : Visibility.Visible;
        VersionButton.Content = compact ? Version : "Version " + Version;
#if DEBUG
        VersionButton.Content = compact ? "Test" : "Test build of " + Version; // it has the number of the last release until the next one
#endif
        VersionButton.Padding = new Thickness(compact ? 8 : 12, 0, 0, 0);
        StatusLabel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }
}
